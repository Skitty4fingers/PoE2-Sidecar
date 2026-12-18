# PoE2 Sidecar

A small, read-only Windows companion for **Path of Exile 2**. It sits in the tray while you play and:

- **Detects and explains crashes.** It notices when the game exits without "Closing game gracefully", matches the exit with
  Windows' own crash records, classifies the cause (game bug, GPU driver, overlay, hardware, memory, disk) and lists
  client-side fixes to try, in order.
- **Tracks map performance by gateway.** For every area it records gateway, instance server, instance connect time,
  load time, disconnects and crashes from the log. While the game runs it also records ping to the instance server, and the
  game's CPU, GPU, VRAM and RAM use (FPS too, if PresentMon is set up). It then reports trends such as
  "Digsite loads 40% faster on Texas than California".
- **Prepares reports for Grinding Gear Games** when the evidence points at the game or the servers rather than your PC.
  It builds a redacted report and zip. **Nothing is sent automatically**: you review it and post it on GGG's feedback forum
  or email it yourself.
- **Discover crash** button: if the game closed and the sidecar didn't notice (or wasn't running), this re-reads the log
  and Windows crash records for the last 48 hours.
- **Test gateways** button: pings every gateway's official speed-test server (from the game's `gateway_list.txt`).

## Download

**[Download PoE2Sidecar.exe](https://github.com/Skitty4fingers/PoE2-Sidecar/releases/latest/download/PoE2Sidecar.exe)**
(Windows 10/11, 64-bit; a single file, no installer or .NET download needed). Website:
<https://skitty4fingers.github.io/PoE2-Sidecar/>.

The exe isn't code-signed, so SmartScreen may warn on first run (**More info** → **Run anyway**). It is built from this
source by GitHub Actions, and each release has a `.sha256` file to check it against.

PoE2 Sidecar is a fan-made tool, not affiliated with or endorsed by Grinding Gear Games.

## Invisible to the game

The sidecar is strictly an observer:

| It does | It never does |
|---|---|
| Reads `logs\Client.txt` (shared read, never locked) | Write, move or lock any game file |
| Reads `poe2_production_Config.ini` | Change game or Windows settings |
| Lists process names to see whether the game is running | Open a handle to the game process, read its memory, inject code or send input |
| Reads Windows performance counters (served by Windows, not the game) | Hook or overlay the game's rendering |
| Reads Application/System event logs and `%LOCALAPPDATA%\CrashDumps` | Require administrator rights |
| Pings the instance server (one ICMP echo per sample; can be turned off) | Connect to game ports |

It runs at below-normal CPU priority as a normal user (`asInvoker`). The window is an ordinary desktop window, so it
works next to the game in borderless windowed mode. Closing it hides it to the tray; exit from the tray menu.

FPS is optional and comes from Intel's [PresentMon](https://github.com/GameTechDev/PresentMon), which reads Windows'
ETW graphics events (no injection). It needs administrator rights or membership of the *Performance Log Users* group.

## Data sources

| Signal | Source |
|---|---|
| Session start/end, graceful exit | `***** LOG FILE OPENING *****`, `Closing game gracefully` |
| Gateway | `Connected to dal.login.pathofexile2.com in 12ms.`; names from the game's `gateway_list.txt` |
| Instance server, connect time | `Connecting to instance server at …`, `Connect time to instance server was 31ms` |
| Area and load time | `Generating level 66 area "MapExcavation" …`, `[LOADING SCREEN] (Digsite) Duration = 0.75 seconds` |
| Disconnects | `Abnormal disconnect: …` |
| Crash details | Event log *Application Error* 1000 (module, exception code, offset, PID), *Application Hang* 1002 |
| Crash context | GPU resets (Display 4101, nvlddmkm 153), WHEA, resource exhaustion, Kernel-Power 41, disk errors |

Chat, whispers, guild and party lines are skipped everywhere and never stored or reported.

## Build and run

Requires the .NET 10 SDK on Windows.

```powershell
dotnet build
dotnet test
dotnet run --project src/PoE2Sidecar.App
```

Release build (single self-contained exe, as the release workflow builds it):

```powershell
dotnet publish src/PoE2Sidecar.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

To publish a release, push a tag such as `v0.1.0`: `.github/workflows/release.yml` tests, builds and attaches
`PoE2Sidecar.exe` to the GitHub release. The website is `docs/index.html`, served by GitHub Pages from `main`.

Data (SQLite database, settings, reports) lives in `%LOCALAPPDATA%\PoE2Sidecar`. Options:

- `--data <folder>` uses another data folder.
- `--snapshot <folder>` renders each tab to PNG from an off-screen window, then exits (for checking the UI without stealing focus).
- `--no-game` ignores a running game and shows stored data only (with `--snapshot`, for demo screenshots).

To run the smoke test against a real install: `$env:POE2_SIDECAR_SMOKE="1"; dotnet test --filter RealLogSmokeTest`.

## Layout

```
src/PoE2Sidecar.Core      Log parsing, session tracking, crash evidence and rules, perf sampling, trends, reports, storage
src/PoE2Sidecar.App       WPF window and tray icon
tests/PoE2Sidecar.Tests   Unit tests built from real Client.txt lines, plus an opt-in smoke test
```

## Limits

- Ping uses ICMP; if an instance server stops answering, ping shows "no reply" while the game is unaffected.
- Historical runs (from before the sidecar was installed) have log-based metrics only: load time, connect time,
  disconnects and crashes. Ping, CPU/GPU and FPS exist only for runs played while the sidecar was running.
- Windows keeps crash events for a limited time, so very old crashes are matched from the log alone.
- Trends cover the past 7 days by default (change it on the Maps tab). A map is compared across two gateways once it has
  3 runs on each; all maps together need 9 runs per gateway. Only runs from game versions played on both gateways are
  compared, so a patch can't pass for a gateway difference. Each comparison carries a confidence label based on how many
  runs, over how many days, the thinner side has.

## License

[MIT](LICENSE). Path of Exile is a trademark of Grinding Gear Games; this project is not affiliated with them.
