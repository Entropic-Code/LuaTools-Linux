using System.Net.Sockets;
using System.Text;

namespace LuaToolsGui;

/// <summary>
/// Relaunch signalling. Windows uses named events (see Program.cs there); on Linux the live instance
/// listens on a Unix domain socket in $XDG_RUNTIME_DIR, and a second launch writes one line to it and
/// exits. Best-effort: if the socket is gone, the second launch just leaves its pending protocol URL.
/// </summary>
internal static class SingleInstance
{
    private static readonly string SocketPath = Path.Combine(
        Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath(),
        $"luatools-{Environment.UserName}.sock");

    private static Socket? _listener;
    private static CancellationTokenSource? _cts;

    internal static void StartListening(Action<string> onMessage)
    {
        try
        {
            if (File.Exists(SocketPath)) File.Delete(SocketPath);

            _cts = new CancellationTokenSource();
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            _listener.Listen(4);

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
        catch
        {
            // No runtime dir / socket already in use: relaunch signalling degrades to a plain exit.
        }
    }

    internal static void Send(string message)
    {
        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.Connect(new UnixDomainSocketEndPoint(SocketPath));
            using var stream = new NetworkStream(client, ownsSocket: false);
            using var writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine(message);
        }
        catch { /* live instance already gone: nothing to poke */ }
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
