# Changelog

## Unreleased

- **Watch-only LM (`replay-watch`, EXV-51, research prototype).** A Play-button path for the Client:
  start a stripped local LM that answers discovery and boot, offers one chosen replay (ULG 24 role 2,
  same layout as the official LM's post-upload offer) and, if the cab asks, sends it in ULG 26 chunks
  (inferred; a cab opening the replay viewer has not been captured). `WatchStore` writes a
  `29/replay_store` that lists only that file. No hub or matchmaking. Does not skip the game's Replay
  menu. Merged onto the Client's pinned stand-in (6c4f3ec).

- **Names no longer go blank after a loss in free play that never ends (2026-12-05).** When a player loses, or a match
  drops, the cab sends ULG 8 type 5 with a1 = 1 (loss) or 2 (dropped match) and a2 = 0. The official LM spreads id 4 code 10
  with those values and every cab, the sender included, wipes that seat's name block. With the Client's hook patch that
  keeps free play going, the cab never returns to card entry, so the player went on with a blank name (winners send
  (0, 0, 0) and kept theirs; a time rental sends (0, 0, 0) or a2 = 1, so it was never affected). New
  `lmSettings.keepNamesOnLeave` (default OFF, like the official LM; `--lm-keep-names on|off`; settings menu page L): the
  stand-in sends a2 = 1 for that message, the value the official LM spreads when a rental goes on, so the seat is reset
  and the name stays. The relay also applies it to what it forwards to a hub's LM. The Client turns it on by itself when a
  game folder's hook has FreePlayNoEnd or FreePlayNoLimit on. The traffic journal now notes the three values of a leave
  message ("leave values seat a1 a2"). Not run on a cab yet.

- **Team Up and live-monitor parity with the official LM (EXV-43, 2026-12-02 captures).** (1) Same-tick ULG 13
  requests are decided in seat order: the official LM answered seats 2 and 3, who named each other 11 ms apart (seat 3
  first), in one tick and made the lower seat the team opener. The relay node now holds a ULG 13 for 30 ms (from the
  first request of a burst) and decides the burst lowest seat first; with peer sync off, no shared store, or a host that
  cannot send late replies (the plain console host) it is decided on arrival as before. (2) Cosmetic: id 4 code 6 has 0
  at +36 (was the LM id), and codes 0, 1, 2 and 6 send one fixed nonzero word at +40 per process, like the official LM's
  stack leftovers. (3) `lmSettings.liveMonitor` (default ON, set false or `--lm-live-monitor off` for the old behaviour, settings page
  L): a ULG 27 also gets the 128 B id 28 broadcast to every cab, in the captured shape. On by default by decision
  (2026-12-02), although no cab has been run against it yet; if a cab misbehaves at match start, turn it off first.

- **The built-in LM follows the official LM's status table, store state and entry rules (EXV-43, 2026-11-29).** Every
  status type (ULG 8) now spreads the official code with the official values. "In game" no longer reaches the other cabs
  as "terminal left", waiting is code 4 (3), close / reopen team and type 16 use their own codes, leave (5) passes its
  values raw, and queue-for-matching tells nobody. The LM keeps the official per-seat record (entry state, entry order,
  wanted partner, battle flag, name, card, prepare data) and the local teams, and the live 9r carries them with the slot
  and team counts. Registration refuses a duplicate id or seat, a seat beyond the store's connections and a locked LM; a
  card already on a cab is refused; a repeat prepare is ignored and not announced again; status and card messages from a
  terminal that never registered are ignored, as the official LM does. ULG 13 (decide team) is answered as in the 11/27
  capture; ULG 14 gets the official empty return (the room engine is not modelled yet, see PROTOCOL 2d). With peer sync
  off every cab keeps its own state, so nothing changes between homes sharing an LM. Not yet run on a cab.

- **One LM per cab (`RelayOptions.AnnounceToAllowedCabsOnly`, default off).** With `AllowedCabs` set, the periodic LM
  announce goes straight to those cabs on the same ports instead of to the broadcast address, so several stand-in LMs on
  one PC or LAN can each serve one cab without a cab ever hearing a second LM (error 21-11). Discovery replies were
  already direct. Also `RelayOptions.Serial` (null = the blank serial as before). Tested with four LMs on one host:
  discovery, connect, boot, ULG 22, card insert, time-rental boot settings and four replays saved at once into one
  shared replay folder.
- **peerSync on: the LM answers a probe for itself as the official LM does, and the traffic journal shows the mesh
  (2026-11-25, 16:25 PT).** First live run with peerSync on since 1f1b7a6/3e8fac1: cab 1 registered, cabs 2-4 got the
  multi-cab 9r, sent no ULG 22, sent ULG 10 again 5.0 s later, registered, then black screen (the 09:45/13:15
  pattern). Replaying the official 4-cab boot (pass-through 2026-11-24) into the stand-in with peerSync on matches every
  peer list, id 3, 9r slot, peer probe answer and list relay; the one byte-level difference left was the answer to a
  probe for the LM: 128 B / 11 entries (11/17 one-cab template, with index 0x12) where the official LM always sends
  120 B / 10 entries, +0 clock | 2, +36 = +4. With peerSync on the stand-in now sends that 120 B list. The traffic
  journal also lists session control (kind 0, peer list) and clock (kind 4, probes and lists) with `id: -1`, so the
  next boot shows exactly which probe a cab is waiting on. Not yet run on a cab.

- **In-store team list: peerSync on is the official behaviour; the extra id 3 is mesh-off only (2026-11-25, 16:17 PT).**
  Build 1537 (cd19f1e) still showed cab 1 listing 2-4, cab 2 listing 3-4, cab 3 listing 4 and cab 4 nobody: the
  newcomers did get id 3 for every earlier cab, but `bootSettings` was null so peerSync (and the whole mesh) was off.
  The official LM (pass-through 2026-11-24) never sends a newcomer id 3 for earlier cabs; it gives every cab the ctl 0
  peer list on each join, fills the newcomer's 9r with every cab, answers its probes for earlier cabs with their
  clock lists and relays each cab's list to the others. The stand-in does the same with `lmSettings.peerSync: true`.
  The extra id 3 is now sent only with peerSync off, as a stopgap.

- **Fix: later cabs still listed nobody on the in-store team list when peerSync was off (2026-11-25, 15:13 PT).**
  ULG 9 already relayed id 3 for the new cab to the cabs already running, but the newcomer was never told about
  those earlier cabs. With `bootSettings` missing (data copy or Saving the LM settings form can drop `peerSync`),
  the mesh was off: one-cab 9r, requester-only peer list, no probe answers. The stand-in now always tracks listed
  cabs and, on ULG 9, also sends the newcomer id 3 for every cab already listed, in join order. The live 9r,
  ctl 13 peer list and clock mesh still require `peerSync` (the always-on 9r black-screened cabs 2-4).

- **Fix: black screens on cabs 2-4 with peerSync off (2026-11-25).** The live 9r terminal table is sent only with
  `lmSettings.peerSync` on again. Off sends the one-cab 9r template, requester-only peer list and no cab-left notice,
  byte for byte as da595d9: the always-on live 9r below left cabs 2-4 black at boot (13:15 PT). The free-play /
  time-rental change below stays.
- **Fix: uneven in-store team lists after a test-menu reset (peerSync off).** The 9r terminal table is always built
  from the cabs currently connected, even when `lmSettings.peerSync` is off. A re-register replaces that cab's slot
  instead of sending a one-cab table that wiped peers already learned via AddTarget. Four cabs leaving test in the
  same second each see the others. The official-LM mesh (ctl 13 to every cab, cab-left notices, clock mesh) stays
  behind `peerSync`, and **peerSync now defaults to off** (it caused black screens when it was the default).
- **Free play implies time rental off.** If a group has `freePlay: 1` and no `timeRental` value, the boot info now
  also writes `timeRental: 0`, so a test-menu reset does not offer "resume the interrupted time rental" and skip the
  card login. An explicit `timeRental` always wins (EXV-22).


- **Fix (EXV-22): names blank on the next time-rental match with the built-in LM.** The cab state (ULG 8) answers now
  follow the official LM, recorded through the pass-through on 2026-11-24 (4 cabs, time rental, names kept): in-match
  state 8 is spread to every cab as state 6 (was 11), state 5 after results as 10 with +36/+40 cleared (was echoed
  as 5), and the cab's +32 byte is echoed. 2->2, 11->3, 6->11 and the ack-only answer to 10 were already right.
- **LM traffic journal (`RelayOptions.TrafficLogDir`, diagnostics).** A payload-free JSON-lines record of each cab's
  ULG messages to the relay node and the built-in LM's answers: time, seat, cab port, direction, id, flag, length and
  the game's RPC name (ids 3-7 are LM-to-cab calls: AddTarget, SpreadInfo, NoticeEntryCardResult, SpreadPrepare,
  StartInGame; 8-31 are cab-to-LM). Messages the built-in LM can't answer are marked `"unanswered"` and warned once
  per cab and id. No message bytes are written. Keepalive noise (clock, ULG 31 acks, replay chunks, repeated ULG 8
  states) is trimmed. For EXV-22 (names blank after the first match with the built-in LM).
- **Built-in LM relays in-store messages between local cabs (fix).** The real LM relays each cab's new-terminal
  (ULG 3), state (ULG 4) and entry-card (ULG 5) message to every other linked cab. The hub did this in relay mode,
  but a relay node answering locally (Client "Local" mode, or hub down/refused) dropped them, so the cabs never
  heard each other's card session. Suspected cause of names going blank after a match in time rental with the
  built-in LM (official LM keeps them). Local cabs now get them, same as from the hub.
- **Fix: replays from real cabs were refused ("no battle info").** A cab sends a send record (`m_DataType`,
  `m_Category`, `m_IsNeedUpload`, `m_IsForceUpload`) with the replay nested under `m_FileData`; the stand-in looked
  for `.data.m_BattleInfo.*` only. The replay is now taken out of the record and saved rooted at `.data.` like the
  official LM's files. Unrecognised bodies log their key names and are kept in `RelayOptions.ReplayRejectDir`
  (at most 20). (PROTOCOL.md §7)

- **Time rental (`lmSettings.groups[n].timeRental`, `--lm-time-rental 0|1`, settings menu L page).** 1 makes
  the cabs offer time rental at CREDIT MODE SELECT. The field was confirmed on 2026-11-24 by diffing the real LM's
  `testmode_lm.json` before/after turning it on (one key changed; the cabs copied it into `testmode_pcb.json`).
  The wire slot (group +16, 10r offset 56) follows the parser's key order; check it once on a cab (PROTOCOL.md §5.2).
  **On by default:** the boot templates now carry 1 at 10r offset 56 / 9r offset 260, so unset = on;
  `"timeRental": 0` (or `--lm-time-rental 0`) turns it off, and a saved 0 stays off.
- **Replay saving (relay node / Client built-in LM).** The cab's replay offer after each match (ULG 24) is
  answered the way the real LM does: empty return, ULG 25 "send it", then each 256-byte ULG 26 chunk is taken
  and answered. The finished replay is checked (size, CRC-64, svd1 inner check, zlib, battle info) and written
  to `<ReplayFolder>/29/replay_store` with a new first entry in `replay_list.json`. The svd1 "data check" turned
  out to be a CRC-64 (XZ polynomial, no final XOR), so the list can now be rewritten safely; the old list is
  backed up first and a list that fails its checks is left alone. Off unless `RelayOptions.ReplayFolder` is set.
  Answered locally even while relaying. Not yet tested on a real cab. (PROTOCOL.md §7)

- **LM settings sent to cabs are editable (`lmSettings`).** Free play, battle mode, CPU mode,
  training mode and cab counts of the active "GAME PCBs SETTING" can be set in `standin.json`
  (`"lmSettings"`), with `--lm-free-play` / `--lm-battle-mode` / `--lm-cpu-mode` /
  `--lm-training-mode` / `--lm-connection-num` / `--lm-total-connections`, on the settings menu's new
  **L** page, per LM in the hub's `--lms-file`, and for a relay's local fallback with
  `--lm-settings-file`. They patch the boot info (ULG 10r) and its copy in the terminal table (9r).
  Unset = the captured bytes, unchanged. Offsets were checked against the real LM's own settings
  file (PROTOCOL.md §5, which also corrects the record start); the cab's reaction is not yet tested
  on a real cab. Restart the stand-in and reboot the cabs to apply. Coin costs and the other
  unproven fields are only reachable through `lmSettings.raw` (logged as unverified).

- **Relay: a quiet cab is dropped after 15 s, and keeps its seat for 60 s.** The relay used to wait
  120 s with no packets before freeing a cab. It now defaults to 15 s (`--idle-s N`). When the cab
  is dropped, the relay parks the seat locally and delays telling the hub for 60 s (the same window
  as a dropped relay), so the same cab (same TERMINAL No.) can reclaim it after a brief hiccup
  instead of getting 21-01. This works with the current hub; no hub update is required. After the
  hold, the seat is freed and another cab may take it. The standalone stand-in LM is unchanged (120 s).

- **Fix: relay stopped talking to the hub after the last cab left (live 11/18).** The keepalive
  ping loop itself keeps running with no cabs, but when the hub then went quiet the relay logged
  "hub stopped answering" and never retried: tearing down the old TCP connection could hang on a
  stuck read or write, so the reconnect loop never ran and new cabs got 21-01 until the relay was
  restarted. A dead hub connection is now aborted (so pending I/O cannot stall), the relay retries
  with backoff (one short log per attempt), rejoins the same LM, and resyncs seats when cabs are
  still there or come back.

- **Fix: cab-running check mixed up EXVS2IB_V29 and EXVS2IB_V29_P2.** The relay's "is this cab
  running?" check (used before saving `testmode_pcb.json` for a web seat change) compared game
  folders with a path prefix, so a game running from `EXVS2IB_V29_P2` counted as running from
  `EXVS2IB_V29` (and the other way around). It now compares full, normalized folder paths: the
  exe's folder must be the cab folder or a real subdirectory of it. Trailing separators are
  ignored; on Windows the comparison is case-insensitive.

- **Fix: two cabs on the same seat after a test-menu change (live test 11/18).** The relay and the hub
  took a cab's seat from its session port (48000 + seat). The game binds that port once at start, so
  after a test-menu Exit & Save to another TERMINAL No. the port still showed the old seat and a second
  cab on the same number was never refused. The seat is now what the cab says: the terminal index in
  its discovery announce and its ULG 9 registration (and, if neither is known, the seat in its cab id).
  A cab moving onto a seat a live cab holds is refused under `keep` (relay: link dropped, no answers;
  hub: `CabRefused`), logged once as `cab X refused: seat N is taken by cab Y (since ...)`. Same IP and
  port = same cab (reboot and Exit & Save keep the seat); the same IP on a new port is the same cab
  restarted only once its old link is quiet, otherwise a second cab. Exit & Save re-registration is
  logged as the same cab (`same cab as cab N, re-registered; cab N retired`), and a cab restarting on a
  new port retires its old link at once instead of counting twice for up to the idle timeout.

- **Web seat change (test).** Clicking a free seat in the card server's web UI can set your own cab's
  TERMINAL No. (`.TestModeParam.game.networkId` in `29/testmode_pcb.json`) through the hub and your
  relay, so the next cab boot takes that seat. Off unless the relay has `--allow-seat-change` (or
  `"allowSeatChange": true` in `--relay-config`) and `--pcb-config`; only that one value, only while
  the cab is closed, backup first, read back after. The hub needs `--control-token-file` (a separate
  token for the card server) and holds the new seat for the relay for `--seat-hold-s` (120 s). New
  CLI: `relay seat-control`. Older relays and hubs keep working (capabilities are negotiated in
  JOIN). See docs/RELAY.md section 11.

- **Seat protection fixes** from a simulated-cab bug hunt (two homes racing, holds expiring, relay
  and hub restarts, codes, full LMs, churn): held and playing seats now survive a hub restart
  (`--seat-state-file`, default `hub-seats.json`); a relay is matched by name *and* the address it
  connects from, and a second relay with a connected relay's name is refused; seat checks are one
  atomic step; a cab reconnecting its link keeps its seat. See docs/RELAY.md.

- **`relay list-lms --json` / `relay seats --json`** for the launcher's seat map: one versioned JSON
  line (`{"v":1,"ok":true,"relayId":..,"lms":[..]}`, or `ok:false` with `auth|timeout|unreachable`).
  Same data as the text tables: relay names and since-times, never codes or IPs (the error
  line leaves out the hub address too).

Linux version and a friendlier, game-style console.

- **Linux builds** (linux-x64 and linux-arm64, self-contained single file). Tested on Linux with
  simulated cabs over a virtual network; not yet with a real cab.
- **Fix: broadcasts on Linux.** A socket bound to one IP doesn't receive broadcasts on Linux, so
  cabs couldn't find the stand-in. It now also listens on the broadcast addresses (no change on Windows).
- Clean stop on SIGTERM (systemd, `kill`).
- **New console screen** in arcade style (red/black, gold): title bar with a READY / WAITING FOR
  CABS / ERROR badge, a live CABS panel with tags like [CARD IN] [IN BATTLE], recent events with
  HH:mm times and a `[1] CABS [2] SETTINGS [3] HELP [0] QUIT` bar. Redraws in place; 24-bit
  colour, 16-colour fallback, and plain text lines when colours aren't available, are turned off,
  or output is redirected. VT colours enabled on Windows consoles.
- **Settings menu** (`2` / `settings`): Basic page (IP address with an adapter picker, seats) and
  an Advanced page with every other setting. Changes are checked, saved to `standin.json` with
  your comments kept, and applied live where possible (otherwise it says a restart is needed).
- Plain-English messages with a fix for common problems: port in use, IP not on this PC, typo in
  the settings file (with line number), another LM on the LAN (error 21-11 warning).
- Refuses to start a second copy on the same IP.
- First run without `standin.json` finds the LAN IP by itself; with several adapters it asks
  which one and offers to save it.
- Short `help`; everything else under `help advanced`. New `details on|off`, `--verbose` and
  `"verbose": true` to show technical lines on screen. All technical output still goes to the log.
- Two example files: a short `standin.example.json` and `standin.advanced.example.json` with
  every setting.
- Defaults: missing `listen` now means `auto` (was `127.0.0.1`); `logLevel` `info` (was `debug`)
  and `rawPackets` off (was on). Files that set them are unaffected.
- Quitting from the prompt asks for confirmation.
- **Relay 0.3.2-test: fixes from the VPS stress round.** After a hub restart (or a cab that booted
  while the hub was away) the relay resyncs each cab's last hello, terminal, status and card, so
  the hub knows a card is already in. A cab refused a seat asks again every 30 s and gets it when it
  frees up (warned once per reason). `--lms-file` rejects unknown keys and accepts `"public": false`
  (it used to be ignored, leaving the LM public). `relay-token --out` no longer writes a token to a
  file named `--out`. The relay's seat warning shows local time. The hub logs list-only connections
  as one line. A dropped relay's seats are held 60 s for it (others can't grab them during a blip);
  after a reconnect, seated cabs come back before refused ones; messages in flight when the hub
  dies are answered locally at once; "hub unavailable" isn't repeated every 10 s; refusal reasons
  are no longer cut at 64 characters.
- **Relay 0.3.1-test: named LMs and seats.** The hub can host several named LMs (`--lms-file`):
  public or private with a join code, max cabs, group, serial, and isolated or
  shared-experimental sharing. Relays pick one with `--lm` / `--lm-code-file`, and
  `relay list-lms` / `relay seats` show the LM browser and seat map. Relay tokens can be limited
  to some LMs. If an LM is missing, full or refused, the relay answers locally and the cab stays up.
- **Seat map and seat collisions** (stand-in, relay and hub). The CABS panel shows which seats
  are taken. A second cab on a seat that a live cab holds is ignored by default
  (`seatConflict: keep`), with a clear warning naming the seat; `replace` lets the newcomer take
  over.
- Relay: the "another LM is announcing" warning is printed once per LM per minute, not once per seat.
- **Experimental LM relay** (`relay`, `hub`, `relay-token` commands): the relay answers discovery
  and runs the cab links on the LAN, the hub runs the LM remotely over one authenticated,
  encrypted TCP connection. Latency injection for testing. Timing analysis and design in
  docs/RELAY.md. Tested with a simulated cab only.

## v0.1.0-pre (2026-11-17)

First public prototype.

- LM discovery on UDP 49000-49015 and session on 48000, with the real LM's packet layout.
- Session connect/accept, acks, ping/pong, fragmentation of messages over 512 bytes.
- Real-LM boot sequence: boot info, LM info, terminal table, terminal info, version, clock sync, notice.
- Card insert replies and status replies; card, status and join events relayed to other cabs.
- Test menu "Exit & Save" answered like the real LM (no more crash).
- `standin.json` config with command-line overrides, validation and `"listen": "auto"`.
- Interactive console: readable event lines, `status`, `cabs`, `log`, `loglevel`, `reload`, `clear`, `quit`.
- `--headless` mode; log levels, optional raw packet logging, log rotation.
- Tested with 4 cabs through a test matchmaker (cards, a full match, results).

Known gaps: replays (ULG 24/25/26) are not answered; LM settings are a fixed template; 16 seats max.
