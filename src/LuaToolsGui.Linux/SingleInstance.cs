using System.Net.Sockets;
using System.Text;

namespace LuaToolsGui;

/// <summary>
/// Relaunch signalling and the single-instance lock. The live instance listens on a Unix domain
/// socket in $XDG_RUNTIME_DIR; a second launch writes one line to it and exits.
///
/// The socket itself is the lock, not a named <see cref="Mutex"/>: .NET's named mutexes are
/// session-scoped on Unix, so a launch from a terminal and one from the desktop menu (different
/// sessions) both believed they were the first instance and ran parallel copies that fought over the
/// same config files. A live socket answers a probe; a file left behind by a killed instance does not,
/// so a stale entry is simply replaced.
/// </summary>
internal static class SingleInstance
{
    private static readonly string SocketPath = Path.Combine(
        Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath(),
        $"luatools-{Environment.UserName}.sock");

    private static Socket? _listener;
    private static CancellationTokenSource? _cts;

    /// <summary>True when this process owns the socket (i.e. it is the first instance).</summary>
    internal static bool TryClaim()
    {
        if (File.Exists(SocketPath))
        {
            if (Send("ping")) return false;             // a live instance is listening

            try { File.Delete(SocketPath); }            // stale: the owner was killed
            catch { return false; }
        }

        try
        {
            _cts = new CancellationTokenSource();
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            _listener.Listen(4);
            return true;
        }
        catch
        {
            // Bind lost a race with another launch, or the runtime dir is not usable. Running one
            // extra window is better than exiting without showing anything.
            return !File.Exists(SocketPath);
        }
    }

    internal static void StartListening(Action<string> onMessage)
    {
        if (_listener is null || _cts is null) return;

        var listener = _listener;
        var token = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var conn = await listener.AcceptAsync(token);
                    using var stream = new NetworkStream(conn, ownsSocket: false);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    string? line = await reader.ReadLineAsync(token);
                    if (!string.IsNullOrWhiteSpace(line)) onMessage(line.Trim());
                }
                catch (OperationCanceledException) { break; }
                catch (Exception) { /* a client dropped mid-write: keep serving */ }
            }
        }, token);
    }

    /// <summary>
    /// Pokes the live instance. Every step is bounded: a stuck or half-dead listener must never keep
    /// this process (or the click that started it) waiting.
    /// </summary>
    internal static bool Send(string message)
    {
        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            if (!client.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath))
                    .Wait(TimeSpan.FromMilliseconds(400)))
                return false;

            using var stream = new NetworkStream(client, ownsSocket: false);
            using var writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };
            return writer.WriteLineAsync(message).Wait(TimeSpan.FromMilliseconds(400));
        }
        catch
        {
            return false; // live instance already gone: nothing to poke
        }
    }

    internal static void Stop()
    {
        try
        {
            _cts?.Cancel();
            _listener?.Dispose();
            if (File.Exists(SocketPath)) File.Delete(SocketPath);
        }
        catch { /* shutdown is best effort */ }
    }
}
