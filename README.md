# EXVS2 LM stand-in

A clean-room, lightweight stand-in for the arcade **LM** (the in-store server PC) used by
EXVS2 IB, so a player only has to run the **game client** and not the real LM next to it.

**Why:** the real LM is a second full game process. On our test PC it used about **4.4 GB of
RAM**; the stand-in uses about **82 MB** and almost no CPU. That makes a big difference on weak
PCs, where running both the client and the LM was the bottleneck.

Online matching still goes through your card server and the matchmaker as before. The stand-in
only does the LM's job on the local network: it answers the cabs' discovery, keeps their session
alive, replies to the boot, card and status messages, and relays card and status events between
cabs on the same LAN.

This repository contains **no game executables, no game assets and no game code**. The protocol
was worked out from traffic captured on our own test network (see [docs/PROTOCOL.md](docs/PROTOCOL.md)).
Captured LM replies are stored as templates with serials, IDs, times and IP addresses zeroed and
filled in at runtime.

## Status

**Prototype (v0.1.0-pre).** Tested on 2026-11-17 with **4 cabs** on one stand-in through the
LA matchmaker: boot, card insert on every cab, matchmaking, a full match and the results screen.
The test menu's "Exit & Save" works. It has not had a long multi-hour session or a wide tester
run yet, so expect rough edges and keep the real LM around as a fallback.

## Quick start (Windows)

1. Download `Exvs2LmStandin.Host.exe` and `standin.example.json` from the
   [latest release](../../releases) (or the zip, which has both plus this README).
   The exe is a single self-contained file; no .NET install is needed.
2. Put them in a folder and copy `standin.example.json` to `standin.json`.
3. Set `"listen"` in `standin.json` to the IP your cabs use for the LM (the `IpAddress=` the
   real LM used), for example `"192.168.1.50"`. `"auto"` picks this PC's main LAN address.
4. **Close the real LM.** Only one LM may run on a LAN; two LMs give error **21-11**.
5. Start things in this order: **card servers, then the stand-in, then the cabs.**
6. Double-click `Exvs2LmStandin.Host.exe`. It prints a banner with the effective settings, then
   one line per event. Type `help` at the prompt.

You should see `Discovery from Cab 1 ...` and `Cab 1 connected ...` within a few seconds of a
cab booting, then `card inserted` when a card is swiped.

## Console

The host is a normal console app. Double-click `Exvs2LmStandin.Host.exe` (or run it from a
command prompt) and it prints a banner with the effective settings, then one short line per
event, with the local time:

```
14:37:23 Discovery from Cab 1 (192.168.1.51) group 3 port 48004
14:37:24 Cab 1 connected (seat 3, 192.168.1.51)
14:38:02 Cab 1: card inserted
14:38:40 Cab 1 status: in match
14:41:25 WARN  Cab 3: post-result report (id 24, 64 B) not answered yet
14:45:10 Exit & Save on Cab 1
14:47:00 Cab 3 disconnected (timeout, no packets for 120s)
```

Cabs are numbered in the order the stand-in first sees them. The seat is the cab's terminal
index (its session port minus 48001). Pings, acks and the stand-in's own broadcast echoes are
never shown (`status` counts the echoes). Repeated warnings are shown at most once per 30 s,
with a "(+N similar hidden)" count. Hex packet dumps never go to the console; they go to the
log file only, and only when raw logging is on. Warnings are yellow and errors red unless
`consoleColors` is false or `--no-color` is given.

### Console commands

| Command | What it does |
|---|---|
| `help` | List the commands |
| `status` | Uptime, IP and ports, seats used, link state per cab, broadcast echoes, log file |
| `cabs` | Connected cabs: number, seat, address, link state, link age, cards, status, last message |
| `log on` / `log off` | Raw packet (hex) logging to the log file |
| `loglevel error\|warn\|info\|debug` | Log detail level (the console never shows debug lines) |
| `reload` | Re-read the config file. Applies log level, raw logging, log size/count, allowCabs, announce interval and colours live; lists anything else that needs a restart |
| `clear` | Clear the screen |
| `quit` / `exit` | Stop cleanly (Ctrl+C works too) |

## Headless mode (hidden/background runs)

Use `--headless` or `"headless": true` for hidden or scheduled runs. There is no command prompt
and nothing reads stdin. In interactive mode a closed or redirected stdin is also safe: the
prompt turns itself off ("stdin closed; command prompt off") and the stand-in keeps running.

## Configuration reference (`standin.json`)

Settings come from `standin.json` next to the exe (or `--config PATH`). A missing file means
all defaults, which are the same as the old command-line defaults. Command-line options always
override the file. The file is checked on load, and every problem is printed at once, for example:

```
Config errors (C:\...\standin.json + command line):
  - listen: '192.168.1' is not an IPv4 address (use e.g. 192.168.1.50, or "auto")
  - seats: 20 is out of range; must be 1-16 (the LM protocol has 16 terminal slots)
```

Unknown keys are errors too, so a typo is not silently ignored. Comments (`//`) and trailing
commas are allowed. Relative paths (`logDir`, `lmSerialFile`) are relative to the config file's
folder. The LM serial is never printed or logged; the banner only says whether the file was found.

Copy `standin.example.json` to `standin.json` and edit it:

```json
{
  "listen": "auto",
  "seats": 16,
  "discoveryPort": 49000,
  "sessionPort": 48000,
  "announceIntervalMs": 5000,
  "group": 3,
  "sessionMode": "respond",
  "lmSerialFile": null,
  "allowCabs": [],
  "logDir": "logs",
  "logLevel": "info",
  "rawPackets": false,
  "logMaxSizeMb": 20,
  "logMaxFiles": 10,
  "headless": false,
  "consoleColors": true
}
```

| Key | Default | Meaning | Command line |
|---|---|---|---|
| `listen` | `127.0.0.1` | IPv4 to bind. `"auto"` = this PC's primary LAN IPv4: an interface that is up, not loopback/tunnel, has a default gateway, preferring private (192.168/10/172.16) addresses and the adapter's first (primary) address over extra aliases. Link-local 169.254.x is never picked. The banner shows what auto picked. If the PC has an extra IP just for an LM (like .245), set it explicitly. | `--listen` |
| `seats` | `16` | Terminal slots announced, 1-16 (hard limit, see PROTOCOL.md §4) | `--seats` |
| `discoveryPort` | `49000` | First discovery port; seats use `discoveryPort` .. `+seats-1` | `--port` |
| `sessionPort` | `48000` | LM session port (cabs use 48001 + their index) | `--session-port` |
| `announceIntervalMs` | `5000` | LM announce broadcast interval; `0` = off | `--announce-ms` |
| `group` | `3` | Fallback LM group until a cab announces its own | `--group` |
| `sessionMode` | `respond` | `respond` = normal; `off` = log only, never accept a session | `--session-mode` |
| `lmSerialFile` | `null` | File with the 12-digit LM serial; missing = blank serial. Never logged. | `--lm-serial-file` |
| `allowCabs` | `[]` | Only serve these cab IPs; empty = all | `--allow-cab a,b` |
| `logDir` | exe folder | Log folder (files `standin-YYYYMMDD-HHMMSS.log`) | `--log-dir`, or `--log FILE` for an exact file |
| `logLevel` | `debug` | `error`, `warn`, `info`, `debug` | `--log-level` |
| `rawPackets` | `true` | Hex of every packet in the log file (large: MBs per minute with 4 cabs) | `--raw` / `--no-raw` |
| `logMaxSizeMb` | `20` | Start a new file (`name.1.log`, `name.2.log`, ...) at this size | `--log-max-mb` |
| `logMaxFiles` | `10` | Keep this many `standin-*` log files; the oldest are deleted | `--log-max-files` |
| `headless` | `false` | No command prompt / no stdin | `--headless` / `--interactive` |
| `consoleColors` | `true` | Red errors, yellow warnings | `--no-color` |

Disk use for logs is capped at about `logMaxSizeMb × logMaxFiles` (200 MB with the defaults).
Advanced, command line only: `--tick-ms`, `--no-respond`, `--session-request-on-hello`, `--periodic-control`.
`--help` prints the full option list.

### Examples

```
Exvs2LmStandin.Host.exe                                   (uses standin.json if present)
Exvs2LmStandin.Host.exe --listen 192.168.1.50            (override one setting)
Exvs2LmStandin.Host.exe --config D:\lm\tester.json
Exvs2LmStandin.Host.exe --headless --no-raw               (hidden/background run)
```

## Troubleshooting

| Symptom | Likely cause / fix |
|---|---|
| **21-01** (LM disconnected / not found) on the cab | The stand-in is not running, is listening on a different IP than the cab expects, or was started after the cab. Check `listen`, check that Windows Firewall allows the exe (UDP 48000 and 49000-49015), restart in the order card servers, stand-in, cabs. `status` shows whether a cab ever connected. |
| **21-11** | Two LMs on the same LAN: a real LM (or a second stand-in) is still running. Close all but one. |
| Cab never shows up in the console | Wrong IP/adapter. Use the exact IP the cab is configured for instead of `auto`; check `allowCabs` is empty or contains the cab. |
| Cab on an N2N/VPN address (e.g. 10.10.0.x) | Discovery is a LAN broadcast and those cabs also could not reach the matchmaker in our tests. Run the stand-in and cabs on a normal LAN address. |
| Console is noisy / log files big | `loglevel info`, `log off` (raw hex), or set `rawPackets: false`. |

## Known limitations

- **Replays are not recorded.** After results the cab asks the LM to take the replay
  (ULG 24/25/26); the stand-in does not answer these yet, so nothing is written to
  `replay_store`. Matches themselves are not affected.
- **LM settings are not editable yet.** The boot info the cabs get (coin/credit settings,
  free play, CPU/training mode, group sizes) is replayed from a template taken from one real LM.
  Editable settings are planned (see PROTOCOL.md §5).
- **Store name is cab-side.** It never goes through the LM, so it cannot be set here.
- **16 seats max** per stand-in (cabs only search 16 discovery ports).
- **Blank LM serial** by default. `lmSerialFile` can supply one; it is never logged.
- **Exit & Save** in the test menu works now (it crashed in early builds), but be careful and
  keep a backup of your settings.
- One LM per LAN. Several stand-ins on one LAN are untested and likely give 21-11.

## Build and test

Requires the .NET 8 SDK.

```bash
dotnet test
dotnet run --project src/Exvs2LmStandin.Host -- --listen 127.0.0.1
dotnet publish src/Exvs2LmStandin.Host -c Release -r win-x64 --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

See [CHANGELOG.md](CHANGELOG.md) for changes and [docs/PROTOCOL.md](docs/PROTOCOL.md) for the protocol notes.

## License

GPL-3.0. See [LICENSE](LICENSE).
