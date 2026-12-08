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

**Prototype.** v0.1.0-pre was tested on 2026-11-17 with **4 cabs** on one stand-in through a
test matchmaker: boot, card insert on every cab, matchmaking, a full match and the results screen.
The test menu's "Exit & Save" works. It has not had a long multi-hour session or a wide tester
run yet, so expect rough edges and keep the real LM around as a fallback.

The next version (see [CHANGELOG.md](CHANGELOG.md), "Unreleased") adds a **Linux build**, a
game-style console screen with a **settings menu**, and plain-English messages.

## Quick start (Windows)

1. Download `Exvs2LmStandin.Host.exe` from the [latest release](../../releases) (or the zip,
   which also has the example settings and this README). It's a single file; no .NET install needed.
2. **Close the real LM.** Only one LM may run on a LAN; two LMs give error **21-11**.
3. Start things in this order: **card servers, then the stand-in, then the cabs.**
4. Double-click `Exvs2LmStandin.Host.exe`.
   - First run: it finds this PC's network IP by itself. If the PC has more than one network
     adapter, it shows a numbered list, asks which one your cabs use, and offers to save it.
   - If your cabs use a different IP than the one shown (for example an extra IP you added just
     for the LM), press **2** for settings and change **IP address**.
5. Start your cabs. Each one shows up in the **CABS** list within a few seconds.

### What you'll see

```
╔══════════════════════════════════════════════════════════════════════════════╗
║  EXVS2 STAND-IN LM  v0.2.0                           [ READY ]  192.168.1.50 ║
╚══════════════════════════════════════════════════════════════════════════════╝
 4 cabs connected. Good luck out there!
╔═ CABS 4/16 ══════════════════════════════════════════════════════════════════╗
║ CAB 1  │ 192.168.1.51    │ [CARD IN] [IN BATTLE]                             ║
║ CAB 2  │ 192.168.1.52    │ [CARD IN] [IN BATTLE]                             ║
║ CAB 3  │ 192.168.1.53    │ [CARD IN] [SEARCHING]                             ║
║ CAB 4  │ 192.168.1.54    │ [CONNECTED]                                       ║
╚══════════════════════════════════════════════════════════════════════════════╝
 19:02 CAB 1 joined (192.168.1.51)
 19:03 CAB 2 joined (192.168.1.52)
 19:05 CAB 1: card inserted
 19:05 CAB 2: card inserted
 19:32 CAB 3 joined (192.168.1.53)
 19:33 CAB 3: card inserted
 19:42 CAB 4 joined (192.168.1.54)
 [1] CABS   [2] SETTINGS   [3] HELP   [0] QUIT
>
```

On a real console the frame is deep red, the title and keys are gold, and each tag has its own
colour (**[CARD IN]** gold, **[IN BATTLE]** red, **[SEARCHING]** amber). The status badge in the
corner is **[ READY ]** when at least one cab is connected, **[ WAITING FOR CABS ]** before that,
and **[ ERROR ]** for a minute after a problem (the line under the title says what happened and
what to do).

A cab's tags: **[CONNECTING]** (it found the stand-in, link not up yet), **[CONNECTED]**,
**[CARD IN]**, **[SEARCHING]** (looking for a match), **[IN BATTLE]**, **[TEST MENU]**.
Cabs are numbered in the order the stand-in first sees them. The screen keeps the latest events
with the time (HH:mm); everything technical goes to the log file instead.

## Using the console

Type a number or a word and press Enter:

| Key | Word | What it does |
|---|---|---|
| `1` | `cabs` | Your cabs with seat, status, cards and time online |
| `2` | `settings` | The settings menu (below) |
| `3` | `help` | The short command list |
| `0` | `quit` | Stop the stand-in (asks once more to be sure) |
| | `status` | Quick summary: IP, cabs, uptime, log file |

`help advanced` shows the rest:

| Command | What it does |
|---|---|
| `details on` / `details off` | Show technical lines (discovery, ports, sessions) on the screen. Same as `--verbose` or `"verbose": true` |
| `log on` / `log off` | Raw packet (hex) logging, log file only |
| `loglevel error\|warn\|info\|debug` | How much goes into the log file |
| `reload` | Re-read `standin.json`; applies what it can now and says what needs a restart |
| `clear` | Redraw the screen |

Ctrl+C or closing the window also stops it cleanly. Old commands (`exit`, `cabs`, `status`, ...)
still work.

### Settings menu

Press **2**. The **Basic** page has the two things most people change:

```
 OPTIONS  ▸ BASIC

[ 1] IP address          192.168.1.50           restart to apply
      The IP your cabs use for the LM. auto = this PC's main LAN IP.
[ 2] Seats               16                     restart to apply
      How many cabs can join (1-16).

[ A]  Advanced settings (ports, logging, colours ...)
  Saved in C:\Games\lm\standin.json

 Number = change it   A = advanced   B = back to main screen
```

- **IP address** opens a list of this PC's network adapters: type its number, **A** for auto,
  or type an IP.
- **A** opens the **Advanced** page: every other setting, numbered, with its current value.
  Settings with a few fixed values (shown as `◄ info ►`) change to the next value each time you
  type their number; the others ask for a new value.
- Every change is checked first (a bad value is refused with the reason), then saved to
  `standin.json`. Your comments in the file are kept. The menu says **SAVED! Applied now.** or
  **SAVED! Restart the stand-in to use it.**
- **L** opens the **LM settings** page: what the stand-in tells the cabs at boot (free play,
  battle mode, CPU and training mode, cab counts). `template` = the value captured from a real LM.
  These need a stand-in restart and a cab reboot.
- **B** goes back a page; **0** returns to the main screen.

Applied right away: announce interval, allowed cabs, log level, raw packet log, log size and
count, colours, details. Needs a restart: IP address, seats, ports, group, session mode, LM
serial file, log folder, headless, LM settings (plus a cab reboot).

### Messages

Problems are shown in plain words with what to do, for example:

```
Can't start: 192.168.1.60 isn't an IP address on this PC.
Delete standin.json to pick one automatically, or set "listen" to one of this PC's IPs.
```

```
Can't start: port 49000 is already in use.
Another LM or stand-in is probably running on this PC. Close it, then start this again.
```

```
Can't start: a stand-in LM is already running on 192.168.1.50.
Use the one that's already open (check your taskbar or other terminals), or close it and start this again.
```

```
There's a problem in your settings file:
  C:\Games\lm\standin.json: unknown setting at $.seets (line 3); check the spelling against standin.advanced.example.json
```

```
Another LM was found at 192.168.1.20. Close it or you'll get error 21-11.
```

### Plain text mode

If the console can't show colours (or `consoleColors` is off, `--no-color` is given, `NO_COLOR`
is set, or the output goes to a file), the stand-in prints simple lines instead of the full
screen, for example `19:05 CAB 1: card inserted`. The commands are the same. It picks 24-bit
colour where the terminal supports it and falls back to 16 colours otherwise.

## Headless mode (hidden/background runs)

Use `--headless` or `"headless": true` for hidden, scheduled or service runs. It prints three
start lines and then only the important events; there is no prompt and nothing reads stdin.
Stop it with Ctrl+C, by ending the process, or (Linux) with SIGTERM, which shuts down cleanly.
In interactive mode a closed or redirected stdin is also safe: the prompt turns itself off and
the stand-in keeps running.

## Settings (`standin.json`)

Settings come from `standin.json` next to the program (or `--config PATH`). Two examples ship
with it:

- **`standin.example.json`**: the short one. Copy it to `standin.json` if you want a file; you
  don't need one, and the **settings** menu creates and edits it for you.

  ```jsonc
  {
    // The IP your cabs use for the LM. "auto" picks this PC's main LAN IP.
    "listen": "auto",
    // How many cabs can join (1-16).
    "seats": 16
    // Everything else is optional: see standin.advanced.example.json or type "settings" in the app.
  }
  ```

- **`standin.advanced.example.json`**: every setting with its default.

Command-line options always override the file. The file is checked on load and every problem is
listed at once with its line number. Unknown keys are errors too, so a typo is never silently
ignored. Comments (`//`) and trailing commas are allowed. Relative paths (`logDir`,
`lmSerialFile`) are relative to the settings file's folder. The LM serial is never shown or logged.

### Advanced

Every setting (all of them are also on the settings menu's Advanced page):

| Key | Default | Meaning | Command line |
|---|---|---|---|
| `listen` | `auto` | IPv4 to use. `"auto"` = this PC's main LAN IPv4: an adapter that is up, not loopback/tunnel/virtual (Docker, bridges), has a default gateway, preferring private (192.168/10/172.16) addresses and the adapter's first (primary) address over extra aliases. Link-local 169.254.x is never picked. If the PC has an extra IP just for the LM (like .245), set it explicitly. | `--listen` |
| `seats` | `16` | Terminal slots announced, 1-16 (hard limit, see PROTOCOL.md §4) | `--seats` |
| `discoveryPort` | `49000` | First discovery port; seats use `discoveryPort` .. `+seats-1` | `--port` |
| `sessionPort` | `48000` | LM session port (cabs use 48001 + their index) | `--session-port` |
| `announceIntervalMs` | `5000` | LM announce broadcast interval; `0` = off | `--announce-ms` |
| `group` | `3` | Fallback LM group until a cab announces its own | `--group` |
| `sessionMode` | `respond` | `respond` = normal; `off` = log only, never accept a session | `--session-mode` |
| `lmSerialFile` | `null` | File with the 12-digit LM serial; missing = blank serial. Never logged. | `--lm-serial-file` |
| `allowCabs` | `[]` | Only serve these cab IPs; empty = all | `--allow-cab a,b` |
| `logDir` | exe folder | Log folder (files `standin-YYYYMMDD-HHMMSS.log`) | `--log-dir`, or `--log FILE` for an exact file |
| `logLevel` | `info` | `error`, `warn`, `info`, `debug` | `--log-level` |
| `rawPackets` | `false` | Hex of every packet in the log file (large: MBs per minute with 4 cabs) | `--raw` / `--no-raw` |
| `logMaxSizeMb` | `20` | Start a new file (`name.1.log`, `name.2.log`, ...) at this size | `--log-max-mb` |
| `logMaxFiles` | `10` | Keep this many `standin-*` log files; the oldest are deleted | `--log-max-files` |
| `headless` | `false` | No screen or prompt (background runs) | `--headless` / `--interactive` |
| `consoleColors` | `true` | Coloured full-screen display; `false` = plain text lines | `--no-color` |
| `verbose` | `false` | Show technical lines (discovery, ports, sessions) on the screen | `--verbose` / `--details` |
| `lmSettings` | `null` | LM settings sent to cabs at boot (see [LM settings](#lm-settings-sent-to-cabs)); `null` = the bytes captured from a real LM | `--lm-free-play`, `--lm-battle-mode`, ... |

Changed in the next version: a missing `listen` now means `auto` (it used to be `127.0.0.1`), and
`logLevel`/`rawPackets` default to `info`/`false` (they used to be `debug`/`true`). Files that set
these keep working as before.

### LM settings sent to cabs

A real LM sends its test-mode settings ("GAME PCBs SETTING") to every cab when the cab boots. The
stand-in sends the values captured from one real LM unless `lmSettings` changes them:

```jsonc
"lmSettings": {
  "totalConnectionNum": 16,          // cabs in the store, 1-16
  "groups": [                        // settingFile[0].group[0..2]; group 0 is the one you normally want
    { "freePlay": 1,                 // 0 = coins, 1 = free play
      "timeRental": 1,               // 1 = offer time rental (5 credits, 30 min) at CREDIT MODE SELECT (default), 0 = off
      "battleMode": 0,               // 0 = online (WAN). 1-6 = in-store/LAN variants: keep 0 for online play
      "cpuMode": 0,                  // 0-1
      "trainingMode": 0,             // 0-2
      "connectionNum": 16 }          // cabs in this group, 1-16
  ]
}
```

Leave a key out (or `null`) to keep the captured value; an empty or missing `lmSettings` sends
exactly the old bytes. Command line (group 0): `--lm-free-play 0|1`, `--lm-time-rental 0|1`, `--lm-battle-mode 0-6`,
`--lm-cpu-mode 0|1`, `--lm-training-mode 0-2`, `--lm-connection-num N`, `--lm-total-connections N`.
In the settings menu press **L** on the Basic page; `template` = the captured value.

- **When it applies:** at stand-in start (it is a restart setting; `reload` says so). A cab only
  reads these at boot, so reboot the cabs (or let them reconnect) afterwards.
- The effective values are logged at start (`lm setting : group[0] ... freePlay 1 (set)`).
- **Relay hubs:** each LM in `--lms-file` takes the same `"lmSettings"` object (docs/RELAY.md §10.2).
  A relay's local fallback reads one from `--lm-settings-file FILE`.
- Every named field's position was checked against the real LM's own settings file
  (docs/PROTOCOL.md §5). **Whether the cab acts on each value has not been tested on a real cab
  yet.** `timeRental` is named since 2026-11-24: the real LM's settings file changed only
  `settingFile[0].group[0].timeRental` (0 -> 1) when time rental was turned on, and the cabs copied it into
  their own `testmode_pcb.json`; its wire slot (+16) still comes from the key order, so check it on a cab
  once (docs/PROTOCOL.md §5.2). **Time rental is on by default** (the template carries 1, as the operator's real
  LM does since 2026-11-24); set `"timeRental": 0` or `--lm-time-rental 0` to turn it off. A saved 0 stays off. Coin costs (credits per play), event and LAN battle time limit fields are not
  named because their positions are not proven; `"raw": [{ "offset": N, "value": V }]` writes any
  4-byte value inside the settings records (offsets 28-804) for experiments and is logged as
  UNVERIFIED.

### Store terminal sync and LAN matching (2026-11-24)

Two more keys inside `lmSettings` (they send no settings bytes; restart to change):

```jsonc
"lmSettings": {
  "peerSync": true,      // default on since 2026-12-04 (omit the key, or null): the official-LM mesh — live
                         // terminal table of every connected cab, peer list on every join, cab-left notices, and
                         // the clock mesh. false = the one-cab replies (9r template, requester-only peer list),
                         // as da595d9. A saved false stays off. A single cab is harmless (the list has only that cab).
                         // The mesh black-screened cabs 2-4 on 2026-11-25 before the clock mesh was included.
  "lanMatching": false,  // EXPERIMENTAL, default off, no effect yet: reserved for in-store (LAN) matching. Its clock
                         // mesh moved into peerSync. Room formation is not built (never captured)
  "keepNamesOnLeave": false, // default off (the official LM's behavior). On = a loss or a dropped match in free play that
                         // never ends (the Client's hook patch) resets the seat but keeps the player's name: the stand-in
                         // sends a2 = 1 in the leave spread (id 4 code 10) instead of 0. The Client turns it on by itself.
  "liveMonitor": true    // default on (since 2026-12-02). Answers a cab's live-monitor check (ULG 27) with the id 28
                         // broadcast to every cab, like the official LM. false = the old behaviour (the return only).
                         // Not run on real cabs yet.
}
```

Command line: `--lm-peer-sync on|off`, `--lan-matching on|off`, `--lm-live-monitor on|off`, `--lm-keep-names on|off` (stand-in and relay); settings menu page L.
`"peerSync": false` gives exactly the old answers. Details: docs/PROTOCOL.md §3c.

Disk use for logs is capped at about `logMaxSizeMb × logMaxFiles` (200 MB with the defaults).
Command line only: `--tick-ms`, `--no-respond`, `--session-request-on-hello`, `--periodic-control`.
`--help` prints the full option list.

```
Exvs2LmStandin.Host.exe                                   (uses standin.json if present)
Exvs2LmStandin.Host.exe --listen 192.168.1.50             (override one setting)
Exvs2LmStandin.Host.exe --config D:\lm\tester.json
Exvs2LmStandin.Host.exe --headless                        (hidden/background run)
Exvs2LmStandin.Host.exe --verbose                         (technical lines on screen)
```

## Linux

Self-contained builds for **linux-x64** and **linux-arm64** (Raspberry Pi 4/5 and other 64-bit
ARM boards). No .NET install is needed.

```bash
tar xzf exvs2-lm-standin-<version>-linux-x64.tar.gz
cd exvs2-lm-standin-<version>-linux-x64
chmod +x Exvs2LmStandin.Host
./Exvs2LmStandin.Host                      # first run finds your LAN IP (asks if there are several)
./Exvs2LmStandin.Host --listen 192.168.1.50
```

The screen, menu and settings are the same as on Windows. Use a terminal at least 80x25; any
modern terminal (GNOME Terminal, Konsole, Windows Terminal over SSH, tmux) shows colours.

**Ports.** UDP **48000** and **49000-49015** are above 1024, so no root or `setcap` is needed. If
a firewall is on, open them:

```bash
# ufw (Ubuntu, Mint, ...)
sudo ufw allow 48000/udp
sudo ufw allow 49000:49015/udp

# firewalld (Fedora, openSUSE, ...)
sudo firewall-cmd --permanent --add-port=48000/udp --add-port=49000-49015/udp
sudo firewall-cmd --reload
```

**Broadcasts.** Cabs find the LM by LAN broadcast. On Linux a socket bound to one IP doesn't
receive broadcasts, so the stand-in also listens on the broadcast addresses (255.255.255.255 and
your subnet's, e.g. 192.168.1.255) on the same ports. Replies still go out from the `listen` IP.
Nothing to set up.

**Running in the background (systemd).** Example unit, `/etc/systemd/system/exvs2-lm-standin.service`:

```ini
[Unit]
Description=EXVS2 Stand-in LM
After=network-online.target
Wants=network-online.target

[Service]
WorkingDirectory=/opt/exvs2-lm-standin
ExecStart=/opt/exvs2-lm-standin/Exvs2LmStandin.Host --headless
Restart=on-failure
# Any normal user that owns the folder; root is not needed.
User=lmstandin

[Install]
WantedBy=multi-user.target
```

`systemctl stop` sends SIGTERM, which stops the stand-in cleanly. Logs go to `logDir` as usual
and the important events also show in `journalctl -u exvs2-lm-standin`.

### Cabs under Wine or Proton on the same Linux PC

**Not tested yet**; this is what to expect from how Wine and Linux handle these sockets.

- **Easiest: run the stand-in on another PC** on the same LAN (or give it its own IP, below).
- **Same PC, different IP (recommended).** Give the stand-in its own address on the same network
  and set `listen` to it. Like the real LM's extra IP, for example:

  ```bash
  sudo ip addr add 192.168.1.245/24 dev enp3s0     # your adapter name: ip -br addr
  ./Exvs2LmStandin.Host --listen 192.168.1.245
  ```

  This lasts until reboot. To keep it, add the address in NetworkManager (`nmcli connection
  modify <name> +ipv4.addresses 192.168.1.245/24`) or your netplan/ifupdown config. Point the
  cab's LM IP at that address.
- **Broadcasts between them.** When a Windows program under Wine binds to a specific IP, Wine
  actually binds to all addresses and filters by interface, so a Wine cab still receives
  broadcasts; the stand-in receives the cab's broadcasts through its broadcast listeners. Both
  should find each other on the same PC.
- **Same PC, same IP: avoid.** The cab and the LM both use port 49000 for discovery. With one IP
  only one program can use it cleanly, and one of them may fail to start or miss packets.
- **Fallback: run the Windows exe under Wine** (`wine Exvs2LmStandin.Host.exe`) next to the cab.
  It uses Wine's socket layer, the same as the cab. Use `--no-color` if the Wine console shows
  stray characters.

## Experimental: LM relay

`relay` and `hub` modes let the LM run remotely (for example next to the matchmaker) while a
small relay on the player's LAN answers the cabs' broadcasts and keeps their link up. This is
a prototype, not yet tested with a real cab. See [docs/RELAY.md](docs/RELAY.md). Players can also join a hub with their own card instead of the shared token: [docs/CARD-SIGNIN.md](docs/CARD-SIGNIN.md).

## Troubleshooting

| Symptom | Likely cause / fix |
|---|---|
| **21-01** (LM disconnected / not found) on the cab | The stand-in isn't running, is on a different IP than the cab expects, or was started after the cab. Check the IP on the title bar (settings: **2**), check that the firewall allows UDP 48000 and 49000-49015, restart in the order card servers, stand-in, cabs. |
| **21-11** | Two LMs on the same LAN: a real LM (or a second stand-in) is still running. The stand-in warns when it sees another LM. Close all but one. |
| Cab never shows up in CABS | Wrong IP/adapter. Set the exact IP the cab uses for the LM; check **Allowed cabs** is `all` or includes the cab. `details on` shows every discovery packet. |
| Cab on an N2N/VPN address (e.g. 10.10.0.x) | Discovery is a LAN broadcast and those cabs also could not reach the matchmaker in our tests. Run the stand-in and cabs on a normal LAN address. |
| Screen looks garbled / stray characters | Old console without colour support: set **Colours** to off (or `--no-color`). |
| Log files big | Turn **Raw packet log** off and set **Log detail** to `info`. |

## Known limitations

- **Replays (built-in LM in the Client only).** After results the cab offers its replay to the LM
  (ULG 24/25/26). When `RelayOptions.ReplayFolder` is set (the Client sets it to the LM's game
  folder), the stand-in takes it and writes the `.bin` and a `replay_list.json` entry into that
  folder's `29/replay_store`, like the real LM (PROTOCOL.md §7). The standalone stand-in and relay
  command lines don't save replays yet. Matches are not affected either way.
- **LM settings: only part is editable, and not yet tried on a real cab.** Free play, battle mode,
  CPU mode, training mode and cab counts can be set with `lmSettings` ([LM settings](#lm-settings-sent-to-cabs)).
  Their byte positions are checked against a real LM's settings file, but a real-cab test that the
  game follows them is still to do. Coin costs (credits per play, continue, plus-coin), time rental,
  the event settings and the LAN battle time limit are not named yet: their positions are inferred,
  not proven (PROTOCOL.md §5); `lmSettings.raw` can poke them, unverified. "Coins per credit" is not
  in the LM's boot info at all.
- **Store name is cab-side.** It never goes through the LM, so it cannot be set here.
- **16 seats max** per stand-in (cabs only search 16 discovery ports).
- **Blank LM serial** by default. `lmSerialFile` can supply one; it is never logged.
- **Exit & Save** in the test menu works now (it crashed in early builds), but be careful and
  keep a backup of your settings.
- One LM per LAN. Several stand-ins on one LAN are untested and likely give 21-11. Two copies on
  the same IP are refused at start ("a stand-in LM is already running").
- **Linux and Wine/Proton cabs:** the Linux build is tested on Linux with simulated cabs only (see
  [Linux](#linux)); a real cab under Wine/Proton has not been tried yet.

## Build and test

Requires the .NET 8 SDK.

```bash
dotnet test
dotnet run --project src/Exvs2LmStandin.Host -- --listen 127.0.0.1
# Windows
dotnet publish src/Exvs2LmStandin.Host -c Release -r win-x64 --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
# Linux (x64 / arm64)
dotnet publish src/Exvs2LmStandin.Host -c Release -r linux-x64 --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
dotnet publish src/Exvs2LmStandin.Host -c Release -r linux-arm64 --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

See [CHANGELOG.md](CHANGELOG.md) for changes and [docs/PROTOCOL.md](docs/PROTOCOL.md) for the protocol notes.

## License

GPL-3.0. See [LICENSE](LICENSE).
