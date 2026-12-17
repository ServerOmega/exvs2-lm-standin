# LM relay (EXPERIMENTAL)

**Status: prototype (0.3.2-test: named LMs, LM browser, seat map, state resync after a hub restart).** Tested on a Linux test box
and against a hub on a VPS (over an SSH tunnel), with a simulated cab that replays the
cab side of our real-LM fresh-boot capture, and with injected latency. Not yet tested with a
real cab. Nothing here is needed to use the normal stand-in.

The idea: players shouldn't need to run an LM at all. A small **relay** on the player's LAN
stands in for the LM's network presence, and the LM itself runs remotely on a **hub** (for
example next to the matchmaker).

```
 cab ──LAN broadcast + 60 Hz UDP link──► relay (player's PC / Pi)  ══TCP, encrypted══► hub (VPS)
     ◄── discovery reply, acks, pings ──      answers clock sync     ◄── LM replies ──   runs the LM
```

## 1. Why something has to stay on the LAN

The cab has no "LM IP" setting. It finds its LM by **broadcasting** on UDP 49000-49015 and
waiting for a direct reply (PROTOCOL.md §1). Routers never forward broadcasts, so a server on
the internet can never hear a cab directly. Something on the cab's LAN must answer discovery.
Opening ports on a router does not help.

## 2. Timing findings

From our own captures: a real LM fresh boot with one cab (181 s, 21k datagrams) and nine
stand-in capture-mode logs (cab behaviour when the LM did not answer). Reproduce with
`tools/relay-analysis/lmtiming.py` (captures are not in the repo).

**Link layer (both directions, the whole time):**

| What | Measured |
|---|---|
| Link frames | 60 Hz each way (interval p50 16.7 ms, p99 17-25 ms) |
| Content of a frame | ack (only when something new) + ping(counter) + pong(peer's last counter) |
| Real LM: cab ping → LM pong | p50 6.5 ms, p90 16.4 ms |
| Cab: LM ping → cab pong | p50 10.3 ms, p90 16.4 ms |
| Real LM acks a cab message | ~13 ms (next frame) |
| Cab acks an LM message | ~3 ms |

**Request → reply (real LM):**

| Cab sends | LM replies | Gap |
|---|---|---|
| ctl 2 (hello) | ctl 2 reply | 30 ms |
| ctl 13 | ctl 0, ctl 0, ctl 13 reply | 30 ms |
| ULG 10, 16, 17, 9 (one datagram) | 10r, 16r, 17r, push 3, 9r (fragmented, 3688 B) | 31 ms |
| clock sync ×2 (kind 4) | 40 B + 128 B clock replies | 30 ms |
| ULG 22 | 22r | 30 ms |
| — | push ULG 15 | 4.5 s after 22r |
| ULG 8 (state) | 4 + 31 | 17 ms |
| ULG 12 | 6 + 31 | 17 ms |

The boot is a **dependency chain**: the cab sends each step one frame after the previous
step's replies arrive. Through a remote LM there are **4 round trips** in the boot
(hello, ctl 13, the ULG 10/16/17/9 batch, ULG 22), plus one per card insert or state report.

**Heartbeats:** apart from the 60 Hz link frames there is no periodic application heartbeat.
ULG 8 is sent on state changes (seen at +30 s, +121 s, +179 s). The real LM sent no periodic
ctl 0 during the 3-minute boot capture.

**Cab resends and timeouts (stand-in logs where replies were missing):**

| Situation | Cab behaviour |
|---|---|
| Connect (`c1 02`) never accepted | Repeats every frame (60 Hz) for 255 s+; never gives up at the transport level |
| Reliable message never acked | Resent every **33 ms** (2 frames), no back-off; seen for 62 s |
| Hello never answered | Cab still sent ULG 8 at hello+30 s; the session ended about **62 s** after the hello |
| Wrong (zero) reply to ULG 8 | Link dropped ~24 s later |
| Reply arrives | Accepted whenever it comes; no evidence of a short (sub-second) reply deadline |

So the cab's own timers are tens of seconds, not milliseconds. **Unknown:** whether any
single reply has a deadline of a few seconds (for example the card insert), and how long the
link survives without pings (an older note says about 5 s without acks). The design below
keeps the link local, so the second question doesn't matter for the relay.

## 3. Address checks

Addresses inside the protocol that a relay must keep consistent:

| Where | Carries | In the relay design |
|---|---|---|
| Discovery reply (+4, +64) and its UDP source | LM IP | the relay's LAN IP |
| Accept (`c1 03`) | the cab's IP and port as the LM sees them | filled by the relay (it sees the real LAN address) |
| LM id (ctl 0, id 4, clock-sync target) | `40 64 02 <last octet of LM IP>` | hub derives it from the relay's LAN IP |
| ULG 22 reply (+16, +32) | LM IP, port 48000 | relay's LAN IP |
| ULG 3 / 9r | cab IP and port | copied from the cab's own request |

We could not separate "the cab checks the UDP source" from "the cab checks the payload IP"
because they were always equal in our captures. The clock-sync target **is** checked by our
own responder logic and comes from the LM IP, which shows why a naive forwarder breaks: if the
VPS answered with its own address or the NAT-translated cab address, the LM id, the ULG 22
address and the accept would all disagree with what the cab discovered. In this design every
address the cab sees is the relay's LAN address, exactly as with a local LM.

## 4. Tolerable round-trip time

The relay answers everything time-critical itself (discovery, accept, acks, 60 Hz pings,
resends, clock sync), so internet latency only delays **application replies**.

| RTT to hub | Effect | Confidence |
|---|---|---|
| 20 ms | Indistinguishable from a real LM (which takes 17-33 ms itself) | high |
| 60 ms | Boot +0.25 s, card insert reply ~60 ms | high |
| 120 ms | Boot +0.5 s, card insert ~120 ms | medium-high |
| 200-250 ms | Boot +1 s, card insert ~250 ms | medium |
| > 1 s / packet loss bursts | Probably fine for the cab's tens-of-seconds timers, but untested | low |

Measured on the box (relay + hub as separate processes, simulated cab in a network namespace):
with 0 / 60 / 120 / 250 ms injected, every step's replies arrived in 1-8 / 63-73 / 119-128 /
254-261 ms, and clock sync stayed at 2-3 ms (local). Confidence is "medium" above 120 ms only
because no real cab has seen it yet; the real test in §9 settles it.

## 5. Design

**Chosen: link-terminating relay + remote LM application ("split at the reliable layer").**

- **Relay (local):** answers discovery with its own LAN IP and broadcasts LM announces; runs one
  `CabLink` per cab (connect/accept, cumulative acks, 60 Hz ping/pong, resend every 250 ms,
  c0 fragmentation and reassembly, duplicate suppression); answers **clock sync** (kind 4)
  itself because it carries timestamps; tunnels whole **control (kind 0) and ULG (kind 2)
  messages** to the hub and sends the hub's replies to the cab reliably.
- **Hub (remote):** runs the same LM logic as the stand-in (`LmApplication`: real-LM boot
  responder + placeholder fallback) per cab, with the relay's LAN IP as the LM address. Each
  relay is one "store": in-store relays (another cab's card, state and new terminal) go to the
  other cabs behind the same relay.
- **Fallback:** while the hub is unreachable the relay answers from the same built-in LM
  (`--no-fallback` turns this off), so a hub outage doesn't stop cabs from booting.

**Rejected:**

- *Transparent UDP forwarder* (relay answers discovery, forwards every session datagram):
  60 Hz pings and acks would cross the internet (~3,600 packets/min per cab each way), the
  accept would carry the NAT address, and any link-layer timeout would turn internet jitter
  into disconnects.
- *VPN / virtual LAN* (WireGuard, ZeroTier, N2N): broadcasts across a VPN are unreliable, it's
  more setup for players, and in an earlier test pointing a cab at an N2N address cut off its
  internet route.
- *Moving more logic local:* the relay already holds the full LM as a fallback; keeping the
  hub authoritative is what makes central settings, logging and future features (replays, LM
  settings, cross-store views) possible.

Honest note: the relay is the stand-in binary in another mode, so on the player's PC it uses
about the same memory as the stand-in (~80 MB). The win over a local stand-in is central
control and updates, not resources. A much smaller relay (a separate small build, or built into
the launcher) is possible later, because the relay-side code is small (`CabLink`, discovery,
tunnel).

## 6. Tunnel protocol (v1)

One TCP connection per relay (default hub port **48100/tcp**), length-prefixed frames
(`u32 LE length | body`, max 1 MB).

```
relay -> hub  "EXLR" 01 | clientNonce[32] | idLen u8 | relayId (UTF-8, 1-64 B)
hub -> relay  "EXLH" 01 | serverNonce[32]
relay -> hub  HMAC-SHA256(token, 'c' | cn | sn | relayId)
hub -> relay  HMAC-SHA256(token, 's' | cn | sn | relayId)     (or closes: wrong token / unknown id)
keys          HKDF-SHA256(token, salt = cn|sn) -> one AES-256-GCM key per direction
frames        counter u64 | AES-256-GCM(message) | tag[16]   (nonce = counter; must be exactly last+1)
```

Messages inside (`TunnelMessage`): `RelayInfo(lanIp, seats)`, `CabUp(key, cabIp, cabPort)`,
`CabDown(key)`, `App(key, kind, payload)` both ways, `Ping(t)` / `Pong(t)` every 2 s
(either side drops the connection after 15 s of silence). `key` is a per-session cab number
chosen by the relay; a cab reboot gets a new key.

Named LMs (0.3.1) add five message types with a JSON body (same layout as `App`):

| Type | Direction | Body |
|---|---|---|
| `List` (7) | relay → hub | empty = all public LMs; or `{"lm":"id","code":"…"}` = just that LM (private with its code) |
| `ListReply` (8) | hub → relay | `[{"id","name","description","cabs","seatsFree","maxCabs","relays","shared","isDefault","seats":[{"seat","relay","sinceUtc"}]}]` |
| `Join` (9) | relay → hub | `{"lm":"id" or null for the default,"code":"…" or null}` |
| `JoinResult` (10) | hub → relay | `{"ok","lm","name","error","group","shared"}` |
| `CabRefused` (11) | hub → relay | UTF-8 reason; this cab gets no seat (LM full, seat collision); the relay answers it locally |
| `Resync` (12) | relay → hub | 0.3.2: App layout; a cab's last hello / ULG 9 terminal / ULG 8 status / ULG 11 card, replayed after `CabUp` when the hub hasn't seen the cab boot. The hub updates its state and sends nothing back |

**State resync (0.3.2).** The relay remembers, per cab, the last control hello, ULG 9, ULG 8 and
ULG 11 it saw (whether the hub or the built-in LM answered). Whenever the tunnel comes up (hub
restart, network drop, a cab that booted while the hub was away) and whenever it asks again for a
refused cab's seat, it sends `CabUp` followed by those messages as `Resync`. The hub runs them
through that cab's LM state and drops the replies, so a hub that restarted mid-session knows
the cab id, status and that a card is in, without the cab rebooting. Resync does not fan out
to other cabs; they already saw those updates before the restart.

**Seats held for a dropped relay (0.3.2).** When a relay's connection ends (crash, network blip,
tunnel stall), the hub keeps its cabs' seats for `SeatHoldMs` (60 s). Only the same relay name with
the same cab address can take a held seat back (keeping its "since" time); everyone else sees it as
taken ("r4 (reconnecting)" in the seat map) and the LM counts it as used. A relay that reconnects
before the hub noticed the old connection died replaces its own stale entries instead of being
refused by itself. Found in the VPS stress round: without this, a relay restarted 10 s after a crash
lost a seat to another home's waiting cab.

**Quiet cab timeout (15 s).** A cab that sends no packets for `--idle-s` seconds (default 15) is
dropped locally (`cab … left (no packets for 15 s)`). Its seat is not given away at once: the relay
parks it locally and delays `CabDown` for `SeatHoldMs` (60 s), so the hub (including one that has
not been updated) still lists the seat as taken. The same cab (same home, same address, same
TERMINAL No.) can come back after a loading hiccup and reclaim the seat instead of getting 21-01.
After that hold, `CabDown` is sent and another cab may take the seat. This is separate from the
60 s hold when the *relay* itself drops. The standalone stand-in LM (not the relay) still uses a
120 s link idle timeout; with peer sync it tells the other cabs the terminal left after **20 s** of silence.

**Terminal presence (2026-11-24, GAPS G1/G2/G4; default on since 2026-12-04).** `lmSettings.peerSync` defaults to on, for
each hub LM and for the relay's local fallback, like the official LM. `"peerSync": false` sends exactly the da595d9
replies: the one-cab 9r template, the requester-only peer list and no cab-left notice (a live 9r with the mesh off
black-screened cabs 2-4 on 2026-11-25 13:15 PT, before the clock mesh was included). The official-LM mesh (the default,
or `"peerSync": true`): 9r lists every connected terminal (card/name/class from the last ULG 11/12, in memory only),
every join (ctl 13) also sends the peer list to all cabs, and Exit & Save or a dropped link sends the cab-left notice
(ctl 0 +16 0x20e340) to the others. A single cab is harmless. When it is on, the relay sends the notice to its local
cabs **at its idle drop** (15 s), not 60 s later when the seat hold ends. It also sends a silent Resync ctl 3 to the hub then (presence gone, seat still held); a new hub forwards the
notice to the other relays on a shared LM, not back to the same relay. An old hub understands Resync and just
discards its replies. No new tunnel opcode. `CabDown` at the end of the hold does not send it again.

**Why keep the relay's 15 s?** The full-bytes pass-through output leaves out keepalive-only datagrams, so the
19-30 s from last recorded message to the official LM's notice is only an upper bound on its true silence timer.
15 s could already match it. Changing the relay's link drop also changes its seat-reclaim behaviour (tested at
15 s), so this patch leaves it at 15 s and sends the notice there; `--idle-s 20` is available for a real-cab comparison.

**Clock mesh (part of peer sync since 2026-11-25).** With `"peerSync": true` the LM caches each cab's 120/128 B
clock list, relays it to the other cabs, and answers peer probes with it (docs/PROTOCOL.md §3c). It used to need
`"lanMatching": true` as well; without it a cab told about other cabs got the 40 B self answer for them, never
finished registering (ULG 10 again after 5 s) and black-screened. With peer sync off, clocks are exactly as before
(non-LM target gets 40 B, own list dropped). `lanMatching` changes nothing for now. On a relay clocks remain local by default: set the flag/file **on the relay**, not just
the hub. `--remote-clock` moves them to the hub; internet delay makes that unsuitable for real clock sync. This is
LAN matching infrastructure only: ULG 7/13/14/30 and actual room formation have not been captured and are still
unimplemented. Do not expect battleMode 1-6 to work yet. No Client or matchmaker setting was changed.

**After a reconnect, seated cabs first (0.3.2).** Cabs the hub had refused stay local on reconnect
and ask again on the retry timer, so after a hub restart the cabs that were seated get their seats
back first instead of racing a refused cab for them.

**Seat protection hardening (seat-protection simulation, Nov 2026).**
- *Seats survive a hub restart.* The hub writes who sits where to `--seat-state-file` (default
  `hub-seats.json` in its working folder, `none` turns it off) every 2 s and on stop. On start, every
  seat from a file younger than 10 minutes is held for its relay for `SeatHoldMs` (60 s), so a seat
  held for a reconnecting relay, or a playing cab whose relay is slower to reconnect than another
  home's retrying cab, is not lost to the restart. The file has relay names, relay addresses and cab
  LAN addresses: it is written user-only and never logged.
- *A relay is its name plus where it connects from.* Taking back a held seat and replacing a stale
  entry need the same relay name **and** the same remote address, and a JOIN is refused with
  "another relay called 'X' is already connected from somewhere else" while a relay with that name
  (any case) is connected from another address. Before, two homes sharing a token and a relay name
  (and the usual 192.168.1.x LAN) could knock each other's playing cab off its seat. A home whose
  public IP changes while its relay is down gets its seats after the hold instead.
- *One decision per cab.* Seat checks and taking the seat happen under one lock; a seat being taken
  back from the hold can no longer slip to another relay in between (and the held seat is kept when
  the cab is refused).
- *A cab reconnecting its link keeps its seat.* The relay tells the hub the old link is down only
  after the cab is up again under its new key; the hub swaps the two in one step (no moment with the
  seat free, and a full LM doesn't refuse the cab's own new link).

**In-flight messages when the hub dies (0.3.2).** Messages sent to the hub but not answered when
the tunnel drops are answered by the built-in LM right away (or queued with `--no-fallback`),
instead of each cab waiting for its own retry. In the stress round every tunneled cab lost one boot
step per hub kill before this.

**Refused cabs ask again (0.3.2).** A cab the hub refused (LM full, seat taken on a shared LM)
is answered locally, and the relay asks the hub for its seat again every `JoinRetryMs` (30 s).
The warning is printed once per reason; when the hub takes the cab back the relay logs
"got a seat on the hub".

A 0.3.1 relay sends `Join` right after the handshake and waits for `JoinResult` before
`RelayInfo`. A 0.3.0 relay never sends `Join`; the hub puts it on the default LM when its
`RelayInfo` arrives, so old relays keep working.

## 7. Threats and mitigations

| Threat | Mitigation |
|---|---|
| Stranger connects to the hub | Mutual HMAC challenge-response with a per-relay token; unknown id and wrong token look the same; 5 s handshake timeout (was 10 s); max relays (64, sign-ins in progress count too) and cabs per relay (16) |
| Token theft from the wire | The token is never sent; nonces make each proof single-use |
| Eavesdropping (card chip ids are in ULG 11) | AES-256-GCM on every frame after the handshake |
| Tampering, replay, reordering | GCM tag + strict frame counter; any failure ends the connection |
| Fake hub (DNS hijack) | The hub must prove the token too, or the relay refuses it |
| Token in logs or reports | Never printed or logged (tested); `relay-token` writes a 600-mode file and prints only the path; `EXVS2_RELAY_TOKEN` also accepted |
| Hub on the open internet | Plain TCP port: put it behind a firewall rule for known relay IPs if possible. Since 2026-11-24: frames before the handshake is done are at most 8 KiB (was 1 MiB), bigger frames are read in 64 KiB pieces as the bytes arrive, at most 128 sign-ins in progress (`--max-pending`) and 8 per address (`--max-pending-per-ip`), 60 new connections per address per minute (`--connects-per-ip`; loopback is not limited) |
| Player addresses in the hub log | Public addresses are logged masked (`203.0.x.x`, IPv6 first 48 bits); LAN and loopback stay whole. `--log-full-ips` logs them whole |
| Malicious relay | Can only affect its own "store": messages are bounded (256 KB) and keyed per relay. On a *shared* LM it can send card/state updates to the other homes' cabs (that is what sharing means), so only share an LM between people you trust |
| Guessing private LM names or codes | Unknown LM, not-allowed private LM and wrong code all get the same answer; codes are compared in constant time (SHA-256), never logged or listed; the relay reads its code from a file and never prints it |
| A token used for the wrong LM | `--relays-file` lines can list the LMs each token may list and join |
| IPs of other homes | The LM list and seat map show the relay's name (`--relay-id`, default the PC name), never an IP. On a *shared* LM the cabs themselves still receive each other's LAN IPs inside the game's own messages (see §10.3) |

Not protected: someone with the token can act as that relay. Use one token per relay
(`--relays-file`) so a leaked token can be revoked alone.

## 8. Limits

- A message already sent to the hub is lost if the tunnel drops before the reply (the relay
  acked it to the cab). The cab would then wait for its own timeout. Messages that arrive while
  the hub is down are answered locally (fallback) or queued (`--no-fallback`, up to 512).
- In-store relays only reach cabs behind the same relay (isolated LMs, the default), and not at
  all in fallback mode. Shared LMs are experimental (§10.3).
- After a hub restart the relay resyncs each cab's last hello, terminal, status and card (0.3.2).
  Anything else the hub learned before the restart is gone; other cabs aren't re-told.
- Replays (ULG 24/25/26) and LM settings are not handled, the same as the stand-in.
- One TCP stream: a lost packet delays later replies by one retransmit (head-of-line blocking).
  Replies are small and rare, so this is acceptable for the prototype.
- TCP needs the hub port reachable from the player (no inbound port on the player side).

## 9. Running it

```bash
# once: make a token (printed nowhere); copy the same file to the hub and the relay
./Exvs2LmStandin.Host relay-token relay.token

# remote (VPS)
./Exvs2LmStandin.Host hub --listen 0.0.0.0:48100 --token-file relay.token
#   firewall: allow 48100/tcp (ideally only from the relay's public IP)

# player's LAN (replaces the LM and the stand-in on that LAN; same ports 48000 + 49000-49015/udp)
./Exvs2LmStandin.Host relay --hub hub.example.org:48100 --token-file relay.token --listen 192.168.1.50
```

Test aids: `--inject-rtt-ms N` / `--inject-jitter-ms N` on either side, `--verbose` for debug
lines (round trip to the hub every 2 s). `tools/relay-analysis/simcab.py` is the simulated cab.

### Proposed real test, in order

1. **Box only (done):** relay + hub with 0-250 ms injected, simulated cab.
2. **Real cab, local hub, injected latency:** on the game PC, run the hub on 127.0.0.1 and the
   relay on the LM IP the cabs use, with `--inject-rtt-ms 120`, then 250. Needs the existing
   stand-in closed first (same ports). Boot a cab, insert a card, play one online match, open the
   test menu and "Exit & Save". Pass = no 21-01, card accepted, match and results normal.
3. **Real cab, hub on the VPS:** same, with the hub on the VPS (allow 48100/tcp) and no injection.
4. **Hub outage:** stop the hub mid-session, then start it again; the cab should stay up.

## 10. Named LMs, the LM browser and seats (0.3.1)

### 10.1 What it does

One hub can host several **named LMs** ("main", "casual", "tournament", …). Each relay picks one
when it connects; without `--lm` it gets the hub's default. A 0.3.0 hub/relay pair behaves exactly
as before: one public LM called `main`.

```mermaid
flowchart LR
  subgraph HomeA["Home A (LAN)"]
    CabA1["Cab seat 1"] & CabA2["Cab seat 2"] <-->|"discovery, 60 Hz link,<br/>clock sync"| RelayA["Relay A<br/>--lm casual"]
  end
  subgraph HomeB["Home B (LAN)"]
    CabB1["Cab seat 3"] <--> RelayB["Relay B<br/>--lm casual"]
  end
  subgraph HomeC["Home C (LAN)"]
    CabC1["Cab seat 1"] <--> RelayC["Relay C<br/>--lm friends + code"]
  end
  subgraph Hub["Hub (VPS)"]
    Main["LM 'main' (default)"]
    Casual["LM 'casual'<br/>seats 1,2 (A) 3 (B)"]
    Friends["LM 'friends' (private)"]
  end
  RelayA <==>|"JOIN casual<br/>encrypted tunnel"| Casual
  RelayB <==>|"JOIN casual"| Casual
  RelayC <==>|"JOIN friends + code"| Friends
  Casual -.->|"shared LMs only (experimental):<br/>card/state/new-terminal updates<br/>fan out to every home"| RelayA & RelayB
  RelayA -.->|"LM missing / full / hub down:<br/>answer locally"| RelayA
```

### 10.2 Hub configuration (`--lms-file`)

```jsonc
{
  "default": "main",                 // what relays without --lm get (default: the first LM)
  "lms": [
    { "id": "main", "name": "Main" },
    { "id": "casual", "name": "Casuals", "description": "anyone welcome", "maxCabs": 8, "group": 3 },
    { "id": "friends", "name": "Friends", "visibility": "private", "joinCodeFile": "friends.code" },
    { "id": "lan-party", "name": "LAN party", "sharing": "shared-experimental", "seatConflict": "keep" }
  ]
}
```

| Field | Meaning |
|---|---|
| `id` | 1-32 of `a-z 0-9 - _`; what `--lm` uses |
| `name`, `description` | shown in the LM browser |
| `visibility` | `public` (listed) or `private` (not listed; joining needs the code). `"public": true/false` works too; both at once must agree. Unknown keys are an error (0.3.2), so a typo can't silently make a private LM public |
| `joinCode` / `joinCodeFile` | code for a private LM (a file next to the list is better; never logged) |
| `maxCabs` | 1-16 (the discovery ports 49000-49015 make 16 the hard limit per LM) |
| `group` | discovery group the relay uses until a cab announces its own |
| `serialFile` | LM serial sent to this LM's cabs (never logged) |
| `sharing` | `isolated` (default) or `shared-experimental` (§10.3) |
| `seatConflict` | shared LMs: `keep` (default) or `replace` (§10.4) |
| `peerAddress` | shared LMs: `lan` (default) or `public-experimental` (§10.3, *Peer addresses*) |
| `lmSettings` | LM settings this LM sends to its cabs at boot (free play, battle mode, CPU/training mode, cab counts); same object as `standin.json`'s `lmSettings` (README, PROTOCOL.md §5). Missing = the captured real-LM bytes. Checked at hub start; logged per LM |

`--relays-file` lines are `relayId token [lm1,lm2]`. The optional list (or `*` = any) limits
which LMs that token may see in the list and join; a relay limited to `casual` that asks for the
default `main` is refused.

Relay side:

```bash
./Exvs2LmStandin.Host relay list-lms --hub hub.example.org:48100 --token-file relay.token
LM             NAME                   CABS   FREE  SEATS TAKEN            DESCRIPTION
main           Main *                 0/16   16    -
casual         Casuals [shared]       3/8    5     1,2,3                  anyone welcome
* = the hub's default LM. Join one with: relay --lm ID ...   Seat map: relay seats --lm ID ...

./Exvs2LmStandin.Host relay seats --hub hub.example.org:48100 --token-file relay.token --lm casual
LM 'casual' (Casuals) [shared: one store across homes]: 3/8 cabs, 5 free
  seat  1  TAKEN  home-a since 21:04
  seat  2  TAKEN  home-a since 21:06
  seat  3  TAKEN  home-b since 21:10
  seat  4  free
  ...
./Exvs2LmStandin.Host relay --hub hub.example.org:48100 --token-file relay.token --lm friends --lm-code-file friends.code
```

Add `--json` to `list-lms` or `seats` for one machine-readable line (used by the launcher's seat
map): `{"v":1,"ok":true,"relayId":"home-a","lms":[{"id":..,"seats":[{"seat":1,"relay":"home-a","sinceUtc":..}]}]}`.
A seat held for a dropped relay shows its name with ` (reconnecting)`. Errors are
`{"v":1,"ok":false,"error":"auth|timeout|unreachable","message":..}` with exit code 1.

**Fallback.** If the chosen LM doesn't exist, the token may not use it, the code is wrong or
the LM is full, the hub answers `JoinResult` with the reason; the relay logs it once
(`hub refused LM 'x': …; answering cabs locally`), answers its cabs from the built-in LM so they
still boot, and asks again every 30 s. If a single cab gets no seat later (LM became full, seat
collision), the hub sends `CabRefused`; the relay replays that cab's not-yet-answered messages
through the built-in LM and keeps answering it locally. The cab stays up either way.

### 10.3 Isolated vs shared LMs (shared is experimental)

**Isolated (default).** Relays on the same named LM share its name, its seat limit and the LM
browser entry, but each relay is its own store: in-store updates (ULG id 3 new terminal, id 4
state, id 5 entry card) only go to cabs behind the same relay. For each cab this is exactly what
a stand-in on its own LAN does today, so it is the safe default. The same seat number in two
homes is fine.

**Shared (`"sharing": "shared-experimental"`).** All cabs on the LM are one store. The hub fans
in-store updates out to every cab on the LM, on every relay. What each cab sees:

| Field | Value the cab sees | Why it stays consistent |
|---|---|---|
| Discovery reply, accept, ULG 22 LM address | its **own** relay's LAN IP | each relay answers for itself; the hub builds replies with that relay's IP |
| LM id (ctl 0 request +24, clock target, id 4 +36) | `0x00026440 \| lastOctet(own relay IP) << 24` | the hub rewrites every 4-byte-aligned copy of the sender relay's LM id in a fanned-out update to the receiver relay's LM id |
| Its own seat | the seat it chose (session port 48000 + seat) | the hub refuses a second cab with the same seat on another relay (§10.4) |
| Other cabs (id 3 new terminal, id 4, id 5) | their real cab id, seat, **their own LAN IP and port** | not rewritten (unless `peerAddress` is `public-experimental`, below) |

Why it is experimental and off by default:

1. **Unreachable peers.** id 3 tells a cab another terminal's LAN IP and port. On a real LAN the
   cabs can reach each other; across homes they can't (different private networks, maybe even
   the same `192.168.1.x` addresses). We don't know yet whether a cab tries to talk to the other
   terminals directly (in-store matching, terminal list checks) and what it does when that fails:
   anything from "nothing" to an error screen.
2. **Same LM id in two homes.** If two relays have the same last IP octet, their cabs see the
   same LM id; harmless in our tests, untested with real cabs.
3. **Trust.** A relay on a shared LM can push card/state updates to the other homes' cabs.
4. Not tested with real cabs at all.

So: use `isolated` for public LMs; try `shared-experimental` only between trusted homes, after
the real-cab test of the isolated mode passes.

**Peer addresses (`"peerAddress": "public-experimental"`, 2026-12-07, untested with real cabs).**
For in-store features where two cabs talk to each other directly (for example picking a partner
in another home), a cab must be able to reach the other cab. With this option the hub shows each
cab the cabs of *other* homes at their home's internet address (the address that home's relay
connects to the hub from) and their game port (48000 + seat), in ULG id 3 and the 9r terminal
table. Cabs in the same home still see each other's LAN address, and every other LM is unchanged.

- Each home must open its cab's game port (UDP 48000 + seat) on its router at the same number
  (the Client's router port mapping does this when the router allows it).
- A relay that reaches the hub through a tunnel, from a private or carrier-grade NAT address, or
  over IPv6 has no usable address; the hub logs that once and its cabs keep their LAN address.
- Each home's internet address is shown to the other homes' cabs (inside game messages, not in
  any list or log), so use it only on a private LM (join code) between homes that trust each other.

### 10.4 Seats: who is on which seat, and collisions

A cab's **seat** is the terminal number set in its test menu. Seat N (1-16) = terminal index N-1,
and the cab uses session port 48000 + N. The port only shows the seat **the game started with**: it
binds the port once, and a test-menu Exit & Save to another number keeps the old port (live test
11/18: both cabs on TERMINAL No. 1, ports 48016 and 48003). So the relay and the hub take the seat from
what the cab says: the terminal index in its discovery announce (offset 58) and in ULG 9 (+28), and,
only when neither is known, the cab id (`lastOctet(IP) << 24 | 0x026400 | (0x40 + seat)`, accepted only
when its top byte is the cab's own last octet). The port is the fallback. Same IP and port = same cab;
the same IP on another port is that cab restarted once its old link is quiet (1 s), otherwise a second
cab (refused like any other). Two cabs on
one LAN with the same seat number knock each other's LM session over ("kick each other off the
seat"). Now:

- **Seat map.** The stand-in's CABS panel shows a `SEATS` line (`[4]` taken, `·` free) and the
  CABS screen lists each cab's seat. The hub's LM list carries every taken seat with the relay's
  name (`--relay-id`, never an IP) and since when; `relay seats` prints it as a map and
  `relay list-lms` shows the taken seat numbers.
- **Collision on one LAN (stand-in and relay).** A second cab (different IP) claiming a seat that
  a live cab holds is **ignored by default**: no discovery reply, no link, so the cab already
  playing is never disturbed. The console/log says
  `Seat 4 is already used by CAB 1 (192.168.x.a); ignoring the second cab at 192.168.x.b. Give one
  of them another seat number in its test menu.` (once a minute per cab). A holder that has sent
  nothing for 5 s has left, and the seat is free again. The same cab (same IP) rebooting keeps
  its seat.
- **Collision across relays on a shared LM.** The hub refuses the newcomer with `CabRefused`
  (`seat 4 on shared LM 'casual' is already used by a cab on 'home-a'…`); its relay answers it
  locally (it boots, but outside the shared store). On isolated LMs the same seat in two homes
  is not a collision.
- **Configurable.** Stand-in: `"seatConflict": "keep" | "replace"` (settings menu → Advanced →
  "Seat already taken", or `--seat-conflict`). Relay: `--seat-conflict keep|replace`. Hub: per LM
  `"seatConflict"`. `replace` lets the newcomer take the seat and drops the old cab's link (on the
  hub: the old cab gets `CabRefused` and is answered locally by its relay); the replaced cab can't
  flip it back while the newcomer is active.

Cabs on a non-standard session port (only seen in tests) have no seat number; they are listed
as seat `?` and never collide.


## 11. Web seat change (test, Nov 2026)

A player signed in on the card server's web UI clicks a **free** seat on the LM their paired relay is on. The
cab's own TERMINAL No. decides its seat (session port 48000+N), so the change has to happen in the cab's
settings on the player's PC. The relay does it, because it already runs next to the cab.

**Flow.** Web page -> card server (checks the card session and that this relay is the card's paired relay) ->
`relay seat-control --target RELAY --lm LM --set N --json` -> hub (as the client `seat-control`, with the
**control token**) -> that relay only -> reply back the same way.

**Hub checks** (before the relay is asked): the relay is connected and joined, it announced the `seat1`
capability, the LM matches, the seat is 1-16 and free (not taken by any home's cab, not held for another
home, LM not full; on isolated LMs too, like the web and the launcher). After the relay says Ok the hub checks
again and then holds the seat for that relay for `--seat-hold-s` (default 120 s, listed as `name (reserved)`).
Whichever cab of that relay boots on the seat gets it and the hold is used up. A new pick replaces the old
hold. Seat protection is otherwise unchanged.

**Pair code.** Pairing a card with a relay *name* alone is a claim anyone could make, so with seat change on, the
relay makes a pair code on first start (8 characters, shown as `XXXX-XXXX` on its console and kept in
`seat-pair.code` next to the token file, or `--seat-pair-code-file` / `"pairCodeFile"`). The player gives it to the
web page (or the launcher reads the file) when pairing; the card server keeps it with the pairing and sends it with
each seat command; the hub passes it through without logging it. A wrong or missing code gets `PairCodeWrong`
for set *and* status (status then says nothing about the cab). Delete the file to make a new code (old pairings
stop working).

**Relay checks** (it decides): `allowSeatChange` on (default off), the pair code, `pcbConfigPath` set and the file found,
the cab closed. "Closed" means no `vsac*` process runs from that cab's game folder (a `vsac*` process whose
path can't be read counts as running) and no live session link on the cab's current seat comes from an
address of this PC. Then: backup `testmode_pcb.json.bak-seat-YYYYMMDD-HHMMSS` (last 10 kept), replace the
digits of `.TestModeParam.game.networkId`.`value` only, recompute the svd1 SHA-1, write via a temp file, read
back (must parse, hash, keep the trailing bytes, and differ from the original in that one value only), else
put the original back. Nothing else is changed and nothing is run.

| Relay | |
|---|---|
| `--allow-seat-change` / `--no-seat-change` | turn it on / force it off (flags win over the config file) |
| `--pcb-config PATH` | the cab's `29\testmode_pcb.json`, its `29` folder, or its game folder |
| `--relay-config FILE` | `{"allowSeatChange": true, "pcbConfigPath": "E:\\Games\\...\\29\\testmode_pcb.json", "pairCodeFile": "..."}` |
| `--seat-pair-code-file FILE` | where the pair code is kept (default `seat-pair.code` next to `--token-file`) |

| Hub | |
|---|---|
| `--control-token-file FILE` | turns web seat changes on; make it with `relay-token`; must differ from the relay token |
| `--seat-hold-s N` | hold after a change (default 120, 0 = none) |

Status words (`status` in the JSON): `Ok`, `Status`, `SeatChangeOff`, `PairCodeWrong`, `NotConfigured`, `CabRunning`,
`BadFile`, `BadSeat`, `WriteFailed`, `RelayOffline`, `Unsupported` (relay too old), `WrongLm`, `SeatTaken`,
`SeatHeld`, `LmFull`, `Timeout`, `NotAllowed`, `Invalid`.

**Compatibility.** The relay adds `caps: "seat1"` to JOIN and the hub adds `seatControl: true` to its join
reply; both are JSON fields older versions ignore. The hub sends seat commands only to relays with the cap,
and the relay sends seat reports only to hubs that said `seatControl`, so a new relay on an old hub (or the
other way round) never sends a message type the other side would drop the connection for.
