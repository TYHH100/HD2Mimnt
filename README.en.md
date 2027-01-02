# HD2Mimnt

[中文](README.md) | **English**

A Helldivers 2 mod manager built on .NET 10 and Avalonia, primarily targeting Windows 10/11, with Linux desktop support (via Steam Play / Proton; some features are currently limited).

## Key Features

- **Mod library management**: import, organize and search mods, with support for the nested-archive HD2IR format
- **Configuration system**: multiple profiles for the mods enabled in different scenarios, switched with one click
- **Several deployment methods**: copy, symbolic links, hard links
- **Background tasks**: scanning, importing and deployment run asynchronously with progress reporting and cancellation
- **Plugin system**: an SDK plus a separate host process, so plugins run isolated; supports .NET 10 / .NET Framework 4.8 DLL, Lua, web, and hybrid plugins
- **Plugin development**: the official .NET template, API and AI development guides, and samples live in the independent [HD2Mimnt-Plugin-Template](https://github.com/TYHH100/HD2Mimnt-Plugin-Template) repository

## Tech Stack

.NET 10 · Avalonia · SQLite · CommunityToolkit.MVVM · SharpCompress

## Build and Run

Requires the .NET 10 SDK.

```powershell
dotnet build HD2Mimnt.slnx
dotnet run --project src/HD2Mimnt.UI/HD2Mimnt.UI.csproj

# unit tests and UI tests
dotnet test tests/HD2Mimnt.Tests/HD2Mimnt.Tests.csproj --no-build
dotnet test tests/HD2Mimnt.UITests/HD2Mimnt.UITests.csproj --no-build
```

## Linux Desktop Support

The first Linux release targets Steam + Steam Play (Proton) running Helldivers 2:

- Supported: mod library, import/export, deployment (copy/symlink/hard link), profile switching, plugin install/run (sandbox requires `bwrap`), Steam library and Proton prefix detection, running-game detection via `/proc` (`bin/helldivers2.exe`), `nxm://` protocol registration (`.desktop` + `xdg-mime`), audio preview (requires the system ALSA runtime `libasound2t64` / `libasound2`), and self-update (downloads the `tar.gz` and replaces the install directory via an `sh` script, then restarts; the install directory must be writable).
- Not supported yet (the UI/CLI reports a clear reason): plugin Steam access permission, HellForge integration, CPU core scheduling, plugin Web UI, and glass transparent backdrop.
- Build/run locally: `dotnet build src/HD2Mimnt.UI/HD2Mimnt.UI.csproj -c Release -p:HD2RuntimeIdentifier=linux-x64`, or `dotnet run --project src/HD2Mimnt.UI/HD2Mimnt.UI.csproj -p:HD2RuntimeIdentifier=linux-x64`.
- Release package `HD2Mimnt-<version>-linux-x64[-self-contained].tar.gz`: extract and run `./install.sh` to register the per-user desktop entry and `nxm://` handler (no root needed); see [packaging/linux/README.md](packaging/linux/README.md). The framework-dependent package needs the .NET 10 runtime; the self-contained package does not.
- Note: enable Steam Play for Helldivers 2 and launch the game at least once so that `steamapps/compatdata/553850/pfx` exists. See [platform-and-linux.md](docs/agent-guides/platform-and-linux.md) for conventions, verification commands and pitfalls.

## Project Structure

| Project | Responsibility |
| --- | --- |
| `HD2Mimnt.Core` | Domain entities and interfaces |
| `HD2Mimnt.Infrastructure` | Data access, deployment implementations, workflows |
| `HD2Mimnt.Application` | Business services and orchestration |
| `HD2Mimnt.UI` | Avalonia UI (MVVM) |
| `HD2Mimnt.Cli` | Command-line entry: forwards to a running UI, or runs headless when the UI is closed |
| `HD2Mimnt.PluginSDK` / `PluginHost` / `PluginLua` | Plugin SDK, isolated host process and Lua script runtime |
| `HD2Mimnt.Worker` | Background worker process |

Under `tests/` there are three test projects: unit tests (Tests), UI tests (UITests) and performance tests (PerformanceTests).

## Documentation

- [Documentation navigation](docs/README.md)
- [Release process](docs/RELEASE_PROCESS.md)
- [Contribution rules](AGENTS.md)

## AI Disclosure

This project was developed with the assistance of multiple AI tools (covering code authoring, refactoring and documentation). Since several different AI models were involved, we cannot list each of them by name, so this statement covers them collectively. All AI-assisted output was reviewed, built and tested by humans; the maintainers remain accountable for the quality and correctness of the code.

## License

[MIT](LICENSE)
