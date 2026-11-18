# LM relay (EXPERIMENTAL)

**Status: prototype.** Tested on a Linux test box only, with a simulated cab that replays the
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

## 7. Threats and mitigations

| Threat | Mitigation |
|---|---|
| Stranger connects to the hub | Mutual HMAC challenge-response with a per-relay token; unknown id and wrong token look the same; 10 s handshake timeout; max relays (64) and cabs per relay (16) |
| Token theft from the wire | The token is never sent; nonces make each proof single-use |
| Eavesdropping (card chip ids are in ULG 11) | AES-256-GCM on every frame after the handshake |
| Tampering, replay, reordering | GCM tag + strict frame counter; any failure ends the connection |
| Fake hub (DNS hijack) | The hub must prove the token too, or the relay refuses it |
| Token in logs or reports | Never printed or logged (tested); `relay-token` writes a 600-mode file and prints only the path; `EXVS2_RELAY_TOKEN` also accepted |
| Hub on the open internet | Plain TCP port: put it behind a firewall rule for known relay IPs if possible. No rate limit on failed handshakes yet. |
| Malicious relay | Can only affect its own "store": messages are bounded (256 KB) and keyed per relay |

Not protected: someone with the token can act as that relay. Use one token per relay
(`--relays-file`) so a leaked token can be revoked alone.

## 8. Limits

- A message already sent to the hub is lost if the tunnel drops before the reply (the relay
  acked it to the cab). The cab would then wait for its own timeout. Messages that arrive while
  the hub is down are answered locally (fallback) or queued (`--no-fallback`, up to 512).
- In-store relays only reach cabs behind the same relay, and not at all in fallback mode.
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
