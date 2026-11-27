<p align="center">
  <img width="1920" alt="lt" src="https://github.com/user-attachments/assets/658f539a-f4a9-4ad5-a3a2-6bb7aa6809bd" />
</p>

# LuaTools (Linux)
<p>
  <img align="right" height="250" src="https://github.com/user-attachments/assets/df083fb0-9be7-4690-9f0f-c8b0a73da881" />

  [Discord](https://discord.gg/luatools) • [Website](https://lua.tools) • [Git Mirror](https://git.lua.tools/luatools)

  A Linux desktop client for managing Steam manifest/lua configurations, built with Avalonia on .NET 8.

  LuaTools browses and installs manifest sources, edits `stplug-in` lua files (depot pinning, per-depot
  enable/disable), manages unlocker modes, and injects a companion plugin into Steam's store pages.

  It ships fully translated in 29 languages.
  <br><sub>Found a translation error? Tell us about it over on [Discord](https://discord.gg/luatools)</sub>
</p>

## What it does on Linux

Adding a game writes its `.lua` into Steam's `config/stplug-in`. From there everything is automatic:

- **Licence** — the appid is added to SLSsteam's `AdditionalApps`, so Steam treats the game as owned and
  shows it in the library instead of PURCHASE (`~/.config/SLSsteam/config.yaml`, backed up before the
  first write).
- **Content** — with [slsteam-moon](https://github.com/swwayps/slsteam-moon) as the loader, Steam sizes and
  downloads the game itself. On vanilla SLSsteam, which cannot see an unowned app's depots, LuaTools
  downloads the content with its bundled DepotDownloader and mounts it.
- **Steam visibility** — an `appmanifest_<appid>.acf` is written, the depot manifests are published under
  the names Steam looks for, and the depot decryption keys are stored in Steam's `config/config.vdf`
  (backed up first, validated after writing, rolled back if a write would break the file).
- **Store-page plugin** — injected over the Chrome DevTools protocol into Steam's built-in browser, so the
  "Add via LuaTools" button and `steam://install/` links route to LuaTools.

A background watcher re-checks the `stplug-in` folder, so a lua dropped in by hand (or restored from a
backup) is licensed and mounted too, and an install Steam trimmed is restored without being asked.

## Requirements

- Linux x86_64 with a **native** Steam install (Flatpak and Snap Steam are not supported by the loader
  injection)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) — only to build, or for the one-time
  depot-downloader compile; `installer.sh` produces a self-contained build that needs no runtime
- **SLSsteam** (`LD_AUDIT` shim over `steamclient.so`) for licence injection, and optionally
  **slsteam-moon** for Steam-native downloads

## Build and run

```bash
# .NET 8 SDK required; a user-local install works too:
#   curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0 --install-dir "$HOME/.dotnet"
export DOTNET_ROOT="$HOME/.dotnet"

./run.sh                      # debug build, then launch
./run.sh --no-build           # launch the existing build
./run.sh luatools://add/730   # extra arguments are passed to the app

# or directly:
dotnet build src/LuaToolsGui.Linux/LuaToolsGui.Linux.csproj
dotnet run   --project src/LuaToolsGui.Linux/LuaToolsGui.Linux.csproj
```

`src/LuaToolsGui.Linux` is the front end: the same models, view models and services as the original
Windows client, with an Avalonia UI, sharing the source files in `src/LuaToolsGui` (no fork).

## Install

```bash
./installer.sh                     # install under ~/.local, menu entry included
./installer.sh --prefix /opt/x     # install elsewhere
./installer.sh --uninstall         # remove the program and menu entry (config is kept)
```

`installer.sh` publishes a self-contained build, so the installed app does not need the .NET runtime. The
app registers its `luatools://` URL handler and desktop entry on first start.

## Notes and limitations

- Closing the window minimises to the tray; a click on the icon toggles the window and a middle click
  quits. The tray can be disabled in Settings.
- Steam is discovered in the standard native locations; lua and manifest installs go to the same
  `config/stplug-in` and `depotcache` folders the Windows client used.
- Depot downloads compile DepotDownloaderMod from its pinned source on first use (needs the SDK and
  network once); `LUATOOLS_DEPOTDOWNLOADER=/path/to/binary` overrides that.
- With **vanilla** SLSsteam, Steam plans a 0-byte install for an unowned app and can trim an install down
  to whichever depots it happens to know. That is a loader limitation: install slsteam-moon for Steam's
  own INSTALL button to work normally. LuaTools detects moon and stands down when it is present.
- Windows-only subsystems from the upstream client (OpenSteamTools/BetterSteamTools DLL install,
  Velopack self-update, SteamAutoCrack, CloudRedirect GUI) are not part of the Linux build.

## Upstream

This project is the Linux port of [LuaTools](https://github.com/madoiscool/luatools). The Windows client
stays in `src/LuaToolsGui` as the shared source; the Avalonia front end lives in `src/LuaToolsGui.Linux`.

## Credits / Adjacent software

- [SLSsteam](https://github.com/AceSLS/SLSsteam) — the `LD_AUDIT` loader that injects licences on Linux
- [slsteam-moon](https://github.com/swwayps/slsteam-moon) — SLSsteam fork that reads the luas itself and
  supplies depots, appinfo, manifest pins and depot keys so Steam can install these games natively
- [luatools-moon](https://github.com/swwayps/luatools-moon) — the plugin/installer side of that stack
- [Millennium](https://steambrew.app/): the Steam plugin framework whose injection API this app
  polyfills when Millennium isn't installed
- [DepotDownloaderMod](https://github.com/SteamAutoCracks/DepotDownloaderMod): downloads depot content
  from Steam's CDN, powering the Depots page's Download action. A fork of
  [DepotDownloader](https://github.com/SteamRE/DepotDownloader), fetched and run as a standalone tool
- [Avalonia](https://avaloniaui.net/): the UI toolkit behind the Linux front end

## Licence

MIT. See [LICENSE](LICENSE).

<img width="100%" alt="928c14bad5bbc258894b050af1e17ba8" src="https://github.com/user-attachments/assets/90ed4a2b-6fec-4afa-a56d-4983ea190ddb" />
