# LM stand-in protocol (from captures)

Inferred only from traffic we captured on our own test network, plus the public
message-name list in `fixtures/rpc-names.txt`. This document does not include
executable offsets, game code, or payloads that may contain card identifiers.

## Roles

- **Cabinet (cab):** the game client. At boot it must find an LM, open a session,
  and keep it up. If that fails, or the LM later disappears, the cab shows
  error 21-01.
- **LM / stand-in:** answers discovery, maintains the session, and replies to
  `LG*` (local-group) messages. For an online-only stub we do not implement
  live video, replay shipping, or in-store matchmaking.

## 1. Discovery (UDP)

Cabinets and LMs send a **276-byte** UDP datagram from port **49000** to
`255.255.255.255` port **49000** (captures also show a copy toward port 48000).

Known prefix (little-endian / network order as on the wire):

| Offset | Size | Meaning |
|--------|------|---------|
| 0 | 4 | Tag `33 a0 01 00` (constant in every announce we saw) |
| 4 | 4 | Announcer IPv4 address |
| 8 | 2 | UDP port, little-endian (0xBF68 = 49000 in the samples) |
| 10 | 266 | Not yet decoded. The stand-in zeros these on send and ignores them on receive, as long as the total length is 276 and the tag matches. |

LMs re-announce often; cabinets announce less often. There is no unicast
"LM address" setting in the client config, so a local stand-in must be
reachable by this broadcast (localhost / the cab's adapter).

**Unknown:** whether a unicast announce (for example over Tailscale, which
does not carry broadcast) is accepted; whether bytes 10–275 must match a
checksum or identity field.

### 1a. Decoded announce layout (2026-11-17)

Decoded by comparing a cab announce (stand-in test, 2026-11-17) with a real LM's
broadcast and direct reply (our own capture, 2026-11-14). All integers little-endian;
every byte not listed was zero in every sample.

| Offset | Size | Cab | Real LM | Meaning |
|--------|------|-----|---------|---------|
| 0 | 4 | `33 a0 01 00` | same | tag |
| 4 | 4 | cab IP | LM IP | announcer IPv4 |
| 8 | 2 | 49000 | 49000 | discovery port |
| 12 | 4 | 0 | 0 broadcast / **1 direct reply** | reply flag |
| 16 | 4 | 0x114 | 0x114 | total length (276) |
| 20 | 4 | 1 | 1 | version |
| 24 / 26 | 2+2 | 13 / 30 | 13 / 30 | constants |
| 28 | 4 | `33 a0 01 00` | same | tag repeated |
| 48 | 4 | 1 (fresh boot) / 3 | 3 | group/session value; cab and its LM matched in every capture |
| 56 | 2 | 1 | 2 | role (1 cab, 2 LM) |
| 58 | 2 | terminal index | 0 | cab index (PCB_03 -> 3) |
| 64 | 4 | cab IP | LM IP | announcer IPv4 again |
| 80 | 2 | 48001 + index | 48000 | session port |

The real LM replies directly (flag 1) to the cab's :49000, and broadcasts its announce to
49000-49015 plus the connected cab's session port. A first stand-in test with the fields
after offset 10 zeroed was ignored by the cab (it kept re-announcing every 3 s).

### 2a. Session records and connection setup (2026-11-17)

Verified against our own captures, including a complete p2p connection setup between two
cabs (2026-11-15). **Correction:** a `c4` record is a 20-byte header plus `len` bytes (not 24).

```
c4 rr rr rr | seq u32 | ch u8 kind u8 00 00 | len u32 | ch u32 | payload[len]
c1 01 00 00 | ch u32 | ackSeq u32                         cumulative ack           (12)
c1 02 00 00 | ch u32                                      connect request          (8)
c1 03 00 00 | ch u32 | 0 | peer ipv4 | 12x00 | port u16 | 00 00 | tail u32  accept (36)
c1 05 00 00 | ch u32 | counter u32 | 0 | flag u8 (1 ping / 0 pong) | 7 bytes echoed (24)
```

Channel-1 (LM) `c4` payloads are `[u32 size == len][u16 ULG id][u16 flag][body]`.

Connection setup: the initiator repeats `c1 02` every frame. The responder answers each with
ack(0) + accept (initiator's IP and source port as seen, tail 2) + ping(0). Both sides then send
~60 frames/s of ack + ping + pong, with reliable `c4` messages prepended when there are any.

Stand-in test 2 (2026-11-17 13:00): after a correct discovery reply the cab stopped
announcing and sent `c1 02 | ch 1` to the LM's :48000 at 60 Hz, never getting an accept, and
showed 21-01. The stand-in now answers with the accept. Unknown: whether the accept's tail
is the channel or an address family (2 in the only capture, where the channel was also 2).

## 2. Session framing

After discovery, cab and LM exchange framed packets on the game/LM ports.
The capture parser treats a datagram as a sequence of records:

- **Message** (`0xC4`, kind `2`): 24-byte header + payload. Header includes
  a 32-bit sequence, an 8-bit channel, kind, and a 32-bit payload length.
  Channel 1 is the LM↔cab control channel in our logs. Channels 4 and 13
  were cab↔cab battle traffic and are out of scope for a stand-in.
- **Ack** (`0xC1`, sub `0x01`): 12 bytes, channel + sequence.
- Other `0xC1` subtypes (length 16 or 24) appear in the stream and are
  skipped by the current decoder.

**Unknown:** the ConnectLM handshake that sets up this session (the reliable /
P2P layer). The MVP can decode and emit the framed messages we already saw;
it does not yet claim to complete a fresh handshake with a real cabinet.

## 3. Control payload

The first four bytes of a channel-1 payload are:

- `uint16` message id (little-endian)
- `uint16` flag (0 = request / notice, 1 = reply or ack-style)

Ids 11 and up match the captured name list (`LGEntryCardRequest`,
`LGReportSoftwareVersionRequest`, …). Ids 3–10 were seen but not named in
that list; we treat them as session/boot control:

| Id | Direction (typical) | Length | Role in the MVP |
|----|---------------------|--------|-----------------|
| 8 | cab → LM | 56 | Keepalive / heartbeat |
| 4 | LM → cab | 56 | Keepalive reply |
| 10 | cab → LM | 40 | Boot info request (inferred) |
| 3 | LM → cab | 240 | Boot info reply (inferred) |
| 22 | both | 88 | Software version (`LGReportSoftwareVersionRequest`); flag 1 = reply |
| 11 | cab → LM | 80 | `LGEntryCardRequest` |
| 5 | LM → cab | 80 | Reply to entry-card (inferred) |
| 12 | cab → LM | 160 | `LGEntryPrepareRequest` |
| 6 | LM → cab | 160 | Reply to entry-prepare (inferred) |
| 15 | LM → cab | 456 | `LGNoticeBlackListRequest` (stub may send an empty notice) |
| 31 | cab → LM | 32 | `LGNoticeTournamentStateRequest` (flag 1 in our log) |
| 16 |  |  | `LGEmptyRequest` (named; not in this mid-session log) |
| 17 |  |  | `LGRequestLMScheduleRequest` |
| 20 |  |  | `LGNoticeTestModeDataRequest` |

The stand-in answers 8, 10, 22, 11, 12, and 31, and will answer a synthetic
TestMode / schedule / empty request so a future boot capture can be plugged in.

**Unknown:** field layout inside those payloads. Replies currently copy the
request length, clear bytes that could hold identifiers, and set
`battleMode = 0` in the TestMode *model* (not a raw game dump). A real cabinet
may reject a too-empty body.

## 4. What the stand-in deliberately does not do

- Live monitor video (`LIVE*`, `LGLive*`)
- Replay download / viewing is only a research prototype (saving is §7, offering is §8); a cab opening the viewer has not been captured yet
- In-store LAN matchmaking (`LGEntryMatching`, `LGDecideTeam`, tournament host)
- Cab↔cab battle channels (200–502, etc.)

Online play after boot is the cabinet talking to the card server and
matchmaker, not to the LM.

### 2b. Kind-0 control messages (2026-11-17, test 3)

Fresh boot against the stand-in: discovery, connect/accept and the 60 Hz link all worked.
The cab's first reliable record was a **kind-0** `c4` (seq 1, ch 1, 48 B) — not ULG — and it
resent it every ~33 ms because the stand-in only acked kind-2 records; the cab then showed
21-01 while the link itself stayed up.

All `c4` kinds share one sequence space per channel and must be acked. Kind-0 payloads are
`[u32 size][u16 type][u16 flag][...]` request/answer pairs (flag 0 → flag 1, same type).
Order seen in a p2p setup: initiator type 2 (hello, 48 B) → responder type 2 reply (40 B) and
its own type 0 request (40 B); initiator type 13 → reply (32 B); initiator answers type 0
(32 B). An LM session (2026-11-13) shows the LM answering a cab type 3 with a 32 B reply.
Field placement is in `ControlMessages.cs`; pointer-looking fields are sent as zero.

## 2c. Cab state report (ULG 8) / LM terminal state (ULG 4) / app-ack (ULG 31)

From real-LM captures (unique seqs per cab session):
- The cab sends id 31 flag 1 (32 B, zero body) after **every** LM kind-2 message: an application-level ack.
  The real LM never answers it. Answering it ourselves just creates more traffic.
- Cab id 8 (56 B) is a state report: +24 cab terminal id, +28 state code, +29 sub-state.
  The real LM answers with id 4 (56 B), followed by id 31 flag 1.
- Id 4 layout:
  - +16 = 0x006d6a80 (constant)
  - +24 = echo of the cab id
  - +28 = LM-side state
  - +29 = echo of the cab's +29
  - +36 = peer or LM id
  - +40 = handle or 0xffffffff
- State mapping:

  | Cab state | LM state | LM +36 | LM +40 |
  |---|---|---|---|
  | 11 | 3 | 0 | nonzero handle |
  | 2 | 2 | — | ffffffff |
  | 6 / 8 | 11 | LM id (40 64 02 \<LM last octet\>) | ffffffff |

  (2026-12-02: the 12-02 captures show +36 = 0 for LM state 6 and a nonzero per-process word at +40 for states 0, 1, 2 and 6;
  see §2d.)

- The real LM also sends a kind-0 type-0 control request about every 8 s; the cab answers with flag 1.
- Stand-in test at 13:23 PT, 11/17: the cab sent id 8 with state 11 at hello+30 s. We answered with an all-zero id 4 (no cab id, state 0).
  The cab then dropped the link 24 s later without sending an `ff` record, and showed a disconnect error.

## 2d. Official LM status table, store state and entry rules (EXV-43, 2026-11-29)

Rebuilt from a read-only study of the official LM and checked against the 11/24, 11/25 and 11/27 pass-through
captures. The table above (2c) is superseded; the code is `LmLocalGroup`.

- Cab id 8 body: +24 terminal, +28 type, +32/+36/+40 three values. The LM spreads id 4 (to every terminal, the sender
  included) only when the type's state change succeeds; otherwise only the id 31 ack goes back.

  | Type | Meaning | Spread code (values) | State change |
  |---|---|---|---|
  | 0 | card out | 0 | card cleared (spreads even for an unknown terminal) |
  | 1 | entry state | 1 (a0) | entry state = a0; a0 = 2 also clears anyone waiting for this seat |
  | 2 | two status values | 2 (a0, a1) | both kept in the record |
  | 3 | in game | 4 (4) | entry state 4 (before: echoed as 3, which the cabs read as "terminal left") |
  | 4 | waiting | 4 (3) | entry state 3; nothing while the seat's team is in a room |
  | 5 | leave seat / match | 10 (a0, a1, a2) raw | a1 != 0 leaves the team and resets the seat; a2 = 0 also clears name and card |
  | 6 | leave team | 11 (a0) | leaves its team; a0 != 1 also clears the entry |
  | 7 | close team a0 of group a1 | 5 (a0, a1) | only for a team of at most one member; members go to entry state 4 |
  | 8 | battle flag | 6 (a0) | "not in battle" = a0 != 0 |
  | 9 | reopen team a0 of group a1 | 7 (group * 100 + team, group) | |
  | 10 | queue team for matching | none | members entry state 4 |
  | 11 | exit | 3 | off the terminal list |
  | 16 | | 13 (a0, a1, a2) | |
  | 12-15, 17+ | | none | 15 stores the requested LM input delay |

  A type that needs the terminal's record spreads nothing for a terminal that never registered (ULG 9).
- Store state: one 204-byte record per registered terminal, in registration order; the live 9r carries the records
  byte for byte (16 slots from +16, slot count at +3280), then the local teams (24 B each from +3284: number, seat group,
  two members, member count, auto / open / searching / in-room bytes; count at +3668). Record layout: see `LmLocalGroup`.
- ULG 9 entry target, 9r +12 result: 0 registered; 1 the id or the seat is already registered; 2 seat index at or above the
  store's connection count (LM settings); 3 locked. A refused cab gets only the 9r with the result: no id 3 to anyone.
  (Stand-in difference, on purpose: the same link re-sending ULG 9 for its own id replaces its record.)
- ULG 11 card: 11r +12 = 1 for an unknown terminal or a chip already on any terminal (itself included); otherwise 2, the
  chip is stored and id 5 spreads.
- ULG 12 prepare: accepted only while the entry state is 0 (name, prepare data, entry state 1, next entry order); a
  repeat is ignored (id 31 only, no id 6 spread).
- ULG 13 decide team (body +28 seat group, +32 partner seat index or -1, +36 auto byte): return 32 B, +12 = 2, +16 = 1 when
  the seat opened a team, 0 when it joined one; id 4 code 8 (team number, seat group, wanted partner) spreads. 11/27
  capture: seat 1 asking for seat 4 opened team 0 (flag 1, wanted 3); seat 4 asking for seat 1 joined it (flag 0, wanted
  -1); two seats asking for anyone opened teams 1 and 2 (flag 1).
- Same-tick ULG 13 (12-02 capture, v2): the official LM decides on its own tick and takes the lower seat first. Seats 2
  and 3 named each other 11 ms apart (seat 3 first on the wire, 18:44:16.556 and .567); both were answered at .589
  (33 and 22 ms later) and seat 2 got flag 1 (opener), seat 3 flag 0. The stand-in holds a ULG 13 for
  `LmLocalGroup.DecideWindowMs` (30 ms, from the first request of a burst) and decides the burst lowest seat index
  first, so the lower seat opens. Needs a host that can send the late replies (the relay node does; the plain
  `Exvs2LmStandin.Host` console does not, and decides on arrival) and peer sync on (one shared store).
- ULG 27 live check (3400 B; one cab per match, with a 1104 B ULG 29 right behind it): the official LM broadcasts
  an id 28 (128 B, flag 0) to all four cabs, sender included, ahead of the 31 return; after the 29 it sometimes sends a second
  28 to some of the cabs (to one cab in one match, to three in two, none in the fourth; not tied to the sender), so
  that one is not reproduced.
  Layout of the 28 (dwords): +16 0x6d5a00, +24 1, +28 = the 27's +28, +32 = 0x0a, LM last octet, 0, cab last octet,
  +48 = the 27's +48 (port), +52 2, then two entries for the LM (+60 and +88: 0x0a, LM last octet, 0, 2; +76 / +104 the
  LM session port; +80 2, +108 0), +116 0x7fffffff; +12 and +120/+124 are stack leftovers. Sent by
  default since 2026-12-02 (`lmSettings.liveMonitor`, false = off, the old behaviour); no cab has been run against it yet.
- Leave (ULG 8 type 5, `a0 a1 a2` at +32/+36/+40) and names (2026-12-05). The cab builds it after a match: a loser in free play (or a
  one-credit play) sends `(0, 1, 0)`, a dropped match `(0, 2, 0)`, a winner `(0, 0, 0)`; a time rental sends `(0, 0, 0)`, or
  `(0, 2, 1)` for a dropped match. The LM spreads id 4 code 10 `(a0, a1, a2)` to every cab including the sender; the cab's
  handler (0x14072a9a0) resets the seat's store entry when a1 != 0 and, when a2 == 0, also zeroes the name block and prepare
  data. The game still plays on in free play when the hook's FreePlayNoEnd / FreePlayNoLimit keep it going, and it does not read
  the card again, so the name stayed blank. `lmSettings.keepNamesOnLeave` (default false) sends a2 = 1 in that case (a1 != 0,
  a2 == 0 only); the seat is reset as before (entry state 0, a later prepare is accepted) and a card-out (type 0) still clears
  the name and chip. Never run on a cab yet.
- Id 4 words the official LM leaves unset (12-02 captures): code 6 has 0 at +36 (not the LM id), and codes 0, 1, 2 and 6
  carry a nonzero +40 word that is the same in every message of one LM process (different between processes). The
  stand-in sends one random nonzero word per process. Cosmetic: the cabs do not read it.
- Not modelled yet, the in-store room engine: ULG 14 entry matching (the LM returns an empty response; the room shows up
  as id 4 code 9) and ULG 7 start in game. No capture has either. Needed: a pass-through capture of two teams that are
  decided and then enter matching through to a started battle, with the official LM's id 4 code 9 / ULG 7 traffic.

## 3. Real LM fresh boot (capture 2026-11-17 13:36 PT, real LM + cab 1)

The accept record's tail is **1** for the LM. Tail 2 is what a p2p peer sends.

Large reliable messages (over 512 B) go out as **c0 fragments**, one per datagram, all with the same seq:
`c0 00 00 00 | seq | ch kind 00 00 | idx | count | total | fragLen | 0 | ch | data`, with 512-byte data per fragment.

Order of events, with t measured from the cab's connect request:

| t | Direction | Messages |
|---|---|---|
| 0.00 | cab→LM | c1 02 |
| | LM→cab | ack + accept (tail 1) + ping |
| +0.05 | cab→LM | ctl 2 (hello, 48 B) |
| | LM→cab | ctl 2 reply (40 B): +20 = 0x12, +24 = 1, last 8 bytes echo the request |
| +0.10 | cab→LM | ctl 13 (48 B) |
| | LM→cab | ctl 0 (+16 0x20e310, +24 cab id), ctl 0 (+24 LM id), ctl 13 reply (+16 = 1) |
| +0.13 | cab→LM | ULG 10, 16, 17 and 9 (one datagram), then two ctl 0 replies (+12 = 1) |
| +0.16 | LM→cab | 10r (1136 B, +16 unix time), 16r (640 B, LM serial at +12), 17r (32 B) |
| | LM→cab | push ULG 3 (240 B: cab id, index, IP, port), then 9r (3688 B: terminal table, time, serial) |
| +0.17 | cab→LM | two kind-4 clock-sync records (24 B; target cab id or LM id; flag 0x40 or 0x80) |
| | LM→cab | kind-4 40 B (cab target) and kind-4 128 B (LM target, list of 10 version pairs) |
| | cab→LM | its own kind-4 128 B list (not answered) |
| +0.27 | cab→LM | ULG 22 |
| | LM→cab | 22r (88 B: LM IP and port 48000) |
| +4.8 | LM→cab | push ULG 15 (456 B, contains `http://127.0.0.1/file/`) |
| +30 | cab→LM | ULG 8, state 2 |
| | LM→cab | 4 (state 2, +40 ffffffff) + 31 |
| +63 | cab→LM | ULG 12 |
| | LM→cab | 6 (an echo of the request: +12 0x1d8, +16 0x6d6ee0) + 31 |
| | cab→LM | ULG 8, state 10 |
| | LM→cab | 31 only |

Every LM reply ends with the request's last 8 bytes.

The LM sent no periodic ctl 0 during the 3 minutes of this boot.

`LmBootResponder` replays all of this. `fixtures/reallm-freshboot.json` has the cab id and serial masked.

## 3a. Test menu "Exit & Save" (ctl 3)

The cab sends ULG 8 with state 11, followed by ctl 3 (48 B: +16 0x203850, +24 cab id, +32 1, +36 a small number).

In all 10 real-LM examples, the LM answers with:
- ctl 0 (40 B): +12 a nonzero value, +16 0x0020e340, +24 cab id
- ctl 3 reply (32 B): **+16 = 1**, ending with the request's last 8 bytes
- id 4 (state 3 plus a handle)
- id 31

Our stand-in (31ecee1) answered ctl 3 with +16 = 0 and sent no ctl 0. The cab crashed every time (three crashes on 11/17).

## 3b. Card insert (ULG 11) and multi-cab relays

When a card is inserted, the cab sends ULG 11 (80 B): +24 cab id, +28..+60 the card's chip id as 32 ASCII characters, then a byte.

The real LM (all captured examples) answers right away with:
- **id 5 (80 B)**: an echo of the request, with +12 set to the first 4 chip-id characters, +16 = 0x006d6000 and +64 = 1.
- **id 11 flag 1 (32 B)**: +12 = 2, ending with the request's last 8 bytes.

The real LM also acts as a hub. Other linked cabs receive:
- the same id 5 (another cab's card),
- the id 4 state of every other cab,
- id 3 when a new terminal joins.

Before e02dd07+1 we answered id 11 with a zero-filled id 5 and no id 11 reply. On 11/17 at 2:08 PM PT both cabs froze after a card swipe; the links stayed up and the processes kept responding.


## 3c. Store terminal sync and the clock mesh (pass-through 2026-11-24, 4 cabs)

The official LM, recorded through the stand-in's pass-through mode (4 cabs, time rental, battleMode 0). The capture,
card ids and names stay private; the shapes below are what the built-in LM now copies. GAPS-20261124 G1/G2/G4/G5.

**Peer list (ctl 0, 40 B, +16 0x0020e310, +24 a terminal id).** On each cab's ctl 13, every cab in the LM's list
(the newcomer included) gets the same run of ctl 0, one per id: the terminals still joining (ctl 13 seen, no ULG 9
yet; usually only the newcomer), then the LM id, then every other terminal, each part in join order. 170 in the run.
The only place the built-in LM differs: two cabs joining within the same LM tick (1 ms apart) get one combined list
twice from the official LM; the built-in LM answers each ctl 13 as it comes, so the first of the two lists lacks the
second cab. The old answer (requester only, [cab, LM]) is what `lmSettings.peerSync: false` sends.

**Terminal table (9r, 3688 B).** 204 B slots from +16, slot k = terminal k in join order. An occupied slot is zero
except +0 id, +4 index, +12 IP, +28 port, +52 0xffffffff, +60 0x00010000; while the cab has a card entry (ULG 12 seen):
+32/+36/+44 = 1, +48 = 3, +56 = 2, +61 = 1, +62 = 0 in a match (state 8) else 1, +63..126 = ULG 12 [36, 100) (name),
+127..159 = ULG 11 [28, 61) (chip id string), +164..187 = ULG 12 [108, 132). Empty slots keep the stale bytes the
template has (the settings mirror at 232 lands there); the unix time sits at 220 only while one terminal is listed.
A terminal that leaves is removed; it is appended again when it rejoins. Only 4 slots fit before 832 (another
structure); a 5-cab table was never seen. Checked: the built-in LM fed the run's cab messages rebuilds all 14 9r
of the run with identical occupied slots (the IP aside: the official LM writes the address it sees the cab at).

**Terminal gone (ctl 0, 40 B, +16 0x0020e340, +24 the departed id; +12 LM junk, 0x1e0 here, 0x27e in the 11/17
boots).** To every other listed cab, and to the leaving cab itself on Exit & Save:
- on ctl 3 (Exit & Save), before the ctl 3 reply;
- 19-21 s after the cab's last packet (22:25:21 -> 22:25:40, 41, 42: one per second, a 1 s sweep).

The built-in LM sends it on ctl 3, at the relay's idle drop (15 s, `--idle-s`), and in direct mode after 20 s
without a packet. A hub also tells the cabs of other relays on a shared LM when the cab's CabDown arrives.

**Clock mesh (kind 4).** Each cab probes every terminal on the peer list (24 B, +12 target). The LM answers a probe
for the cab itself with the 40 B reply, for the LM with its list (120/128 B), and for another cab with that cab's
last own list (128 B: +0 LM clock | 2, +8 uptime, +12 0, +20 the target, +24 the probe's echo, +36 = +4, the rest
the cab's). A cab's own list (120/128 B, +8 = +20 = its id, +24 ffffffff x2) goes to every other cab as is, with
+12 = the LM id. Built in with `lmSettings.peerSync` (since 2026-11-25; before, only with `lanMatching`); with peer
sync off every non-LM probe gets the 40 B reply and the lists are dropped, as before.

**Why the mesh without it black-screened cabs 2-4 (2026-11-25).** In the pass-through run every cab probes each
terminal it was told about (itself, the LM, every earlier cab) right after the 9r, and sends ULG 22 only once those
probes are answered (cab 2: 9r 22:15:07.142, probes .155, replies .174, own list .222, ULG 22 .256). The official LM
answers the probe for another cab with that cab's list (128 B) or, before that cab has sent one, with 40 B and then
relays the list when it arrives. The stand-in (peerSync on, lanMatching off at 09:45; c59bbd0's live 9r at 13:15)
gave 40 B and never relayed any list. Every boot with a multi-cab 9r that day: cabs 2-4 sent no ULG 22, sent ULG 10
again 5.0 s later, then registered (09:45, 10:05, 13:15, and the 09:47/09:49 test resets); cab 1, alone in its 9r,
never retried; no boot with the one-cab template retried (10:14-13:36, every seat). The 9r itself matches the official one: the
official run's cab messages fed to the built-in LM rebuild all 14 9r with identical occupied slots, the official
order (join order, newcomer last; peer list newcomer, LM, others), no duplicates on re-registration; only the IP
words (the LM writes the address it sees) and stale template bytes in empty slots and from 832 on differ, as they
do for cab 1, which boots. The 13:15 run had no ctl-0 mesh and still retried, so (inferred) the cab also takes probe
targets, or a wait for them, from the 9r slots, not only from the peer list. Not proven on a cab yet: why the retry then registers, and that the black
screen is this half-registered state.

**Why each cab only listed the cabs after it in Team Select (2026-11-25).** A cab's own list is index/value pairs from
+40 (index u32, value u32). The value's second byte is normally 1, but a cab sometimes sends 2 there (pass-through:
cab 1 at its first boot, cab 3 twice later). The official LM relays the list to the other cabs as is, but every probe
answer it gives for that cab has 1 in every entry (all 26 peer answers in the run). The stand-in answered probes with the
cab's raw copy. A newcomer learns the earlier cabs only from those probe answers, while the earlier cabs learn it from
the relay, so in the live 4-cab test (14:16 PT) cab 1 listed 2-4, cab 2 listed 3-4, cab 3 listed 4 and cab 4 nobody.
The stand-in now sets that byte to 1 in its probe answers; the kept copy and the relay stay as the cab sent them.

**Why the same team-list pattern came back on 2026-11-25 at 15:13 PT (3e8fac1 Client).** The Client's
`data/client.json` had `bootSettings: null` after a data copy (Saving the LM settings form can also drop
`peerSync`), so the mesh — and the flag-byte fix — was off. The 9r stayed the one-cab template, and the
newcomer was not given earlier cabs in the ctl 13 list or as probe answers. The stand-in still relayed
id 3 (LGAddTarget) for each new cab to the cabs already running, which is why cab 1 listed 2-4, cab 2
listed 3-4, cab 3 listed 4 and cab 4 listed nobody. The official LM also only relays id 3 for the newcomer,
but it also fills the newcomer's 9r and answers its probes. The stand-in now always tracks listed cabs
and, on ULG 9, also sends the newcomer id 3 for every cab already listed, in join order, even when
peerSync is off. The 9r, ctl 13 peer list and clock mesh still require peerSync (the multi-cab 9r
without the mesh black-screened cabs 2-4).

**Not seen yet:** in-store matching itself (battleMode 1-6: ULG 7, 13, 14, 30). Every capture so far is online
(battleMode 0); the built-in LM does not answer those calls.

## 4. Seat limit (16)

Checked 2026-11-17 against our captures and the decoded protocol only (no binary work).
Verdict: **16 is a hard limit** for one LM; the stand-in caps `seats` at 16.

- **Discovery ports:** cabs look for the LM on UDP 49000-49015, one port per terminal, so 16
  slots. The stand-in listens on `discoveryPort .. +seats-1`.
- **Terminal index (discovery offset 58):** a u16, so the field itself is wide, but every value
  seen is 0-15 (the four cabs in the 4-cab test used 2, 3, 14 and 15). It drives the session
  port `48001 + index`, so index 15 maps to 48016, the last one.
- **Terminal table (ULG 9 reply, 3688 B):** a 16 B ULG header (size 0x0e68, id 9, flag 1), then
  the asking cab's entry at +16 (cab id), +20 (index), +28 (IP), +44 (session port). The rest is
  the real LM's fixed-size struct, mostly uninitialised memory (pointer-like values), so it is
  not a count-prefixed list. The u32 value **16** at +232 and +244 is the LM's configured
  `settingFile[0].totalConnectionNum` and `group[0].connectionNum` (see §5), not a protocol
  maximum. There is no count field that would let a longer list fit, and the reply length is
  fixed at 3688 B regardless of how many cabs are connected.
- **Terminal info (ULG 3, 240 B):** one terminal per message (cab id at +12/+24, index at +28,
  IP at +36, port at +52); no list and no count.
- **Status (ULG 8 / 4):** state at +28; no seat array.
- Only one real-LM terminal table exists in our captures (a one-cab boot). The limit rests on
  the 16 discovery ports and the 0-15 index range; earlier binary research (outside this repo)
  also found the real LM building exactly 16 terminal ports and slots.

Raising `seats` above 16 would need cabs with terminal index 16+, which the cab's discovery
port range (49000-49015) does not cover. Real arcades with more cabs run several LMs. Doing
that with stand-ins is untested, and two LMs on one LAN caused error 21-11 in an earlier test.


## 5. LM test-mode settings inside the boot messages

The real LM keeps its settings in `29/testmode_lm.json` (`svd1` header, then a flat JSON map of
`.TestModeParam.*` paths to `{value, type}`). It sends its operator settings ("GAME PCBs SETTING",
`gameServerPcb.settingFile[0..4]`) to every cab in the **boot info reply (ULG 10r, 1136 B)**, and
repeats part of them in the **terminal table (ULG 9r)**. `lmSettings` (README) patches these bytes;
`src/Exvs2LmStandin/Lm/LmBootSettings.cs` holds the offsets.

### 5.1 Layout (re-derived 2026-11-21)

Evidence: the 10r/9r templates (capture 2026-11-17 13:36 PT) against that LM's
`29/testmode_lm.json` (written 12:15 PT the same day, read-only), plus the string table of
`vsac29_Release.exe` (the parser's key list, in order: `connectionNum, battleMode, cpuMode,
trainingMode, timeRental, lanBattleTimeLimit, eventBattleRule, eventStageSelect,
eventMatchingWaitType, freePlay`). All values are i32 LE.

- `settingFile[n]` is a 156 B (0x9c) record at **10r offset 28 + 156·n** (n = 0..4, ends at 808).
  Bytes 0-27 are the ULG header plus the unix time (+16).
- **9r** carries 10r bytes 28-384 again at **232** (10r offset + 204): all of `settingFile[0]` and
  the start of `[1]`; the rest of 9r is uninitialised LM memory.

Record layout (offset inside the record):

| Rec. off | Field | Captured (rec 0 / 1-3 / 4) | testmode_lm.json | Status |
|---|---|---|---|---|
| +0 | `totalConnectionNum` | 16 / 4 / 4 | 16 / 4 / 4 | **verified** (distinct values) |
| +4 | `networkGroup` | 0 / -1 / -1 | 0 / -1 / -1 | verified offset; meaning unknown (not named in `lmSettings`) |
| +8 | `useSettingType` | 0 / 0 / 2 | 0 / 0 / 2 | verified offset; meaning unknown (not named) |
| +12 + 40·g | `group[g]` (g = 0..2), 40 B each: | | | |
| &nbsp;&nbsp;+0 | `connectionNum` | 16,4,4 / 4,4,4 / 4,4,4 | same | **verified** |
| &nbsp;&nbsp;+4 | `battleMode` | 0 / 0 / 6 (g0) | same | **verified** (rec 4) |
| &nbsp;&nbsp;+8 | `cpuMode` | 0 / 0 / 1 (g0) | same | **verified** (rec 4) |
| &nbsp;&nbsp;+12 | `trainingMode` | 0 / 0 / 2 (g0) | same | **verified** (rec 4) |
| &nbsp;&nbsp;+16 | `timeRental` | 0 (template now 1, §5.2) | 0 (1 after 2026-11-24) | field verified by a real-LM file diff (§5.2); wire slot inferred (key order) |
| &nbsp;&nbsp;+20 | `lanBattleTimeLimit` | 0 | 0 | inferred (key order; all 0) |
| &nbsp;&nbsp;+24 | `eventBattleRule` | 0 | 0 | inferred (key order; all 0) |
| &nbsp;&nbsp;+28 | `eventStageSelect` | 0 | 0 | inferred (key order; all 0) |
| &nbsp;&nbsp;+32 | `eventMatchingWaitType` | 0 | 0 | inferred (key order; all 0) |
| &nbsp;&nbsp;+36 | `freePlay` | 0 / 0 / 1 (g0) | same | **verified** (rec 4) |
| +132 | `attractSound` | 2 | 2 | verified by value (the only 2); not named |
| +136 | `battleBgm` | 0 | 0 | verified by value; not named |
| +140, +144, +148 | `coinCostSetting.startCost / plusCoinCost / continueCost` | 1, 1, 1 | 1, 1, 1 | block verified; **which is which is unproven** (all 1); order shown is the key-list order only |
| +152 | `coinCostSetting.timeRentalCost` | 5 | 5 | verified by value (the only 5); not named |

Why the record starts at `totalConnectionNum` (and not 24 B earlier, as an older version of this
section said): 9r has record 0 at 232 with zeros before it, and its tail (2, 0, 1, 1, 1, 5) right
after the third group at 364; in 10r the same 2, 0, 1, 1, 1, 5 tail closes record 4 at 784-807. The
old reading put record 0's sound and cost fields inside the ULG header.

The 9 group keys between `connectionNum` (+0) and `freePlay` (+36) exactly fill the 40 B group in
the key-list order, and +0/+4/+8/+12/+36 are pinned by distinct captured values, so +16..+32 are
very likely right, but nothing captured is non-zero there. They stay out of the named settings until
a capture with non-zero values (for example a real LM with time rental or a LAN time limit set)
confirms them, except `timeRental` (§5.2).

### 5.2 Time rental (2026-11-24)

The operator turned on GAME PCBs SETTING > setting file 1 > group 1 > time rental in the official LM's
test menu (about 9:05 AM PT). Read-only copies of the settings files before and after:

- `29/testmode_lm.json` (LM, written 9:08:57 AM PT) against two older copies (11/12 backup and another cab
  folder's 11/14 copy): exactly **one** key differs, `.TestModeParam.gameServerPcb.settingFile.[0].group.[0].timeRental`
  0 -> 1. `coinCostSetting.timeRentalCost` stays 5 (it was already 5); there is no minutes key (30 minutes is
  fixed in the game).
- Every cab's own `29/testmode_pcb.json` was rewritten 2 s earlier (9:08:54-55) with the same key 0 -> 1, so the
  LM pushes this field to the cabs and the cabs store it.
- On the cab: CREDIT MODE SELECT shows 1 CREDIT / 2 CREDIT / time rental (5 credits, 30 min). In time rental
  the session lasts the whole rental, so names are not wiped between matches (card-server issue EXV-4).

The wire slot is `group + 16` (10r offset 56 for group 0, 9r offset 260) from the parser's key order; there is
still no packet capture with a non-zero value there. `lmSettings.groups[0].timeRental` writes it. Check once on
a cab: run the stand-in with `timeRental` 0, boot one cab, and confirm the cab's `testmode_pcb.json` goes to
`group.[0].timeRental` = 0 and CREDIT MODE SELECT disappears; then with the default (1), it comes back.

**Default on (2026-11-24, operator request):** the 10r/9r templates now carry 1 at offsets 56/260, so a stand-in
with no `lmSettings` offers time rental (in a rental names survive between matches). An explicit
`"timeRental": 0` still sends 0. This is the only template byte that differs from the 11/17 capture.

Which group a cab uses: the binary notes (lobbies `analysis/matchmaking.md` §7.2) say the cab picks
one of three entries of the active `settingFile` by schedule (`defaultFile` / `config1` / `config2`);
with the schedule all zero that is entry 0. The LM's `useSettingFile` is 0 and is not located on
the wire, so `lmSettings` edits `settingFile[0]` only.

`battleMode` values (lobbies `analysis/matchmaking.md` §7.2, from the jump table): 0 = WAN (online);
1-6 = in-store/LAN paths. 7+ is not handled by the game.

### 5.2 After the records (10r 808 on): not mapped

Non-zero values: 808 = 1, 960 = 1, 964 = 1, 980 = 1, 1040 = 16, 1044 = 1, 1064 = -1, 1072 = -1,
1084 = 16, 1096 = 2, 1100 = 1. They line up with `settingSchedule.available` (1),
`settingShopMatching` (cpuBattle 1, streak 1), `livemonitor.tournamentSetting` (entryMaxTeam 16,
live 1, entryHour/startHour -1, sound 2) and `closeTimeSetting.timezone` (16), but none is proven,
and `lmSettings` does not touch them (`raw` is limited to 28-804). The `coin.*` block of
`testmode_lm.json` (costs 1/1/1, time rental 5, `coin.freePlay` 0, remoteSetup 1) is **not**
separately visible; an older version of this section read 784-807 as `coin.*`, but those bytes
are record 4's tail. "Coins per credit" does not appear in any LM setting.

ULG 16r (640 B) has 2, 0, 1, 1, 1, 5, 1 at 76-100, the same pattern as a record tail plus one value;
not mapped and not patched.

### 5.3 Needs a real-cab test

Untested: whether a cab acts on any of these values from the LM (rather than its own
`testmode_pcb.json`). Suggested test: one cab, `--lm-free-play 1`, restart the stand-in, reboot the
cab, check the attract/credit screen; then `--lm-cpu-mode 1` / `--lm-training-mode 2`. Keep
`battleMode` 0 (any other value selects in-store play and may stop online matching).

### 5.4 Other notes

- The terminal table (ULG 9) embeds the same records (record 0 totals at +232/+244).
- Store name is **not** an LM setting and is not in any LM->cab message. Each cab reports
  `LocName`/`LocNick`/`PrefCode`/`Addr0`/`Addr1` itself in `RegisterPcb` to the card server;
  those come from the cab's ALL.Net/auth layer.


## 7. Replay saving (ULG 24 / 25 / 26), 2026-11-24

How the real LM gets a replay after each match. Field layout from our own capture of the cab's ULG 24
(2026-11-17) and from reading how the game handles these messages; content checks from our own save files.
The real LM writes the files in **its own** folder (`<LM folder>/29/replay_store`), not on the cabs.

All three are LM calls/returns framed like the others: `[u32 size][u16 id][u16 flag][u32][u32][u64 target][body]`;
a return (flag 1) is 32 B: `+8` the call's `+8`, `+12` u32 a, `+16` u32 b, `+20` the call's u32 just before its
tail, `+24` the call's last 8 bytes (the caller matches the answer with these two).

| Step | Message | Layout |
|------|---------|--------|
| 1 | cab → LM **24** ReplayRecvCheck, 64 B | `+24` u32 sender role (1 = cab), `+28` terminal index, `+32` u32 replay size, `+40` u64 CRC-64 of the replay, `+48` u32 call id, `+56` tail |
| 2 | LM → cab 24 return | a = b = 0 |
| 3 | LM → cab **25** ReplaySendStart, 48 B | `+24` u32 LM index (0), `+28` u32 role (2 = LM). The cab waits ~5 s for this, then gives up. |
| 4 | cab → LM **26** ReplayRecvUpdate, 320 B, one per 256 bytes | `+24` u32 last (1 on the final chunk), `+28` terminal, `+32` role, `+36` seq, `+40` offset, `+44` total, `+48` u32 length (≤ 256), `+52` data[256], `+308` u32 call id, `+312` tail |
| 5 | LM → cab 26 return | a = bytes taken (the cab adds it to its offset; **0 makes the cab stop**), b = ms to wait before the next chunk (the real LM says 62). No answer within ~10 s also stops the cab. |

The real LM only answers a 26 with a non-zero `a` for a cab that made a 24 offer; after the last chunk it checks
the size and the CRC-64 and then saves.

**Content.** The bytes sent are an `svd1` *body* (see the send record below); a `.bin` file is
`"svd1" | u32 1 | u64 body length | SHA-1(first 16 bytes + body) | body`, and the body is
`u64 check | u32 zlib length | u16 0x0389 | u16 0x0064 | zlib(JSON)`. The 8-byte check, unknown until now, is a
CRC-64 of the zlib bytes: reflected, polynomial `0xC96C5795D7870F42` (ECMA-182/XZ), initial value all ones, **no**
final XOR. The CRC-64 in the 24 offer is the same function over the whole body. Checked on our replay files and
`replay_list.json` (2026-11-24, all match).

**What the cab sends is a send record, not the bare replay** (found 2026-11-24 on a real cab: every replay passed the
size/CRC/zlib checks but had no `.data.m_BattleInfo.*`; confirmed in the game's serializer). The record's fields are
`m_DataType`, `m_Category`, `m_IsNeedUpload`, `m_IsForceUpload` and `m_FileData`, and `m_FileData` is the replay
struct itself, so its keys read `.data.m_FileData.m_SaveTimeUTC`, `.data.m_FileData.m_BattleInfo....` and so on
(`m_Category` likely picks the folder: the game knows `replay_store`, `replay_global`, `replay_specific` and
`replay_tounament`). The official LM saves only the replay, rooted at `.data.`; the stand-in does the same
(re-encoded, so the `.bin` is not byte-identical to what the cab sent; a body that already is a bare replay is
still saved unchanged). Everything goes to `replay_store`; the category is logged. A body with neither shape is
refused, its key names (no values) are logged, and a copy is kept in `RelayOptions.ReplayRejectDir` (at most 20).

**Files.** `YYYYMMDD_hhmmss_xxxxxxxx.bin`, the UTC time from the replay's own `.data.m_SaveTimeUTC` (we bump the
8-hex counter instead of overwriting). `replay_list.json` (same container) holds `.list.m_FileList.size` and,
newest first at `[0]`, per entry: `m_FileName` (type 7, base64 of a 260-byte zero-padded
`./29/replay_store/<name>`), `m_SaveTimePosixUTC` (= the replay's `m_SaveTimeUTC`, type 4 `[low, high]`), and every
`m_GameVersion.*` and `m_BattleInfo.*` value copied unchanged from the replay (`.data.` prefix dropped). That copy
matched the real LM's newest entry key for key and value for value.

**Stand-in.** `Replays/ReplayReceiver` answers 24/26 and sends 25; `Replays/ReplayStoreWriter` writes the `.bin`
unchanged and adds the list entry (temp file + move, old list copied to a backup folder first, a list that fails its
own checks is left alone, nothing deleted, list capped at 300 entries with older files kept). The relay answers
these locally even while relaying (`RelayOptions.ReplayFolder`; null = off, offers go unanswered as before).
Not yet confirmed on a real cab.

## 8. Replay offering / watch-only LM (ULG 24 role 2), 2026-11-25 (EXV-51)

How the official LM shares a saved replay with the cabs, and what a watch-only stand-in can do
with that. **A cab actually opening the in-game replay viewer and pulling a file has not been
captured.** The official session we do have (four cabs, two uploads) is: after each upload the
LM offers the re-encoded file to every linked cab, including the uploader, about five seconds
later. None of the cabs answered in that session (they were not in the replay menu).

| Step | Who | Message | What we know |
|---|---|---|---|
| After a save | LM → every cab **24** ReplayRecvCheck, 64 B, role 2 | Same layout as the cab's upload check (§7): size and CRC-64 of the *stored* replay body (not the cab's send record; the official LM re-encodes, so size and CRC differ from the upload). Terminal index is 0. One extra 32-bit field between size and CRC is the same on every official offer; its meaning is unknown. |
| If the cab wants the file (inferred, not seen) | cab → LM **25** ReplaySendStart | By name and by symmetry with §7, this is "send it to me". |
| (inferred) | LM → cab **26** ReplayRecvUpdate, 320 B chunks | Same chunk layout as the cab's upload, with the LM's role. The cab would answer each chunk with a 26 return (bytes taken; 0 = stop), as the LM does when it is the receiver. |

Cabs also have their own `29/replay_store` (byte-identical copies of LM files have been seen
across cabs), and the game's local replay menu (`Replay` → `Local`) loads a file list from disk
(`CAcSeqReplayDiskIo` / `CAcSeqReplayManager`). So a cab may show a list from its own folder
even if it never pulled the LM's offer in that session. The transfer RPCs are the only known
way for the LM to give a cab a file it does not already have.

**Watch-only stand-in.** `replay-watch --file` prepares a folder whose list has only that
replay (`Replays/WatchStore`), starts a local-only node (discovery + boot, no hub), and
(`Replays/ReplayWatch`) offers ULG 24 role 2 after the cab is up. If the cab sends 25, it
sends 26 chunks. That send path is **inferred** and must be confirmed on a cab before a Client
Play button relies on it. A second, non-RPC path is to write the single replay into the cab's
own `29/replay_store` (with a backup); the menu would then list it locally. Neither path skips
the game's menus. Time rental is not required; free play is the default for this mode. The cab
still needs an LM to boot, and almost certainly the card server, because the attract loop
loads server data from it. A plain 127.x listen address is unproven (cabs find the LM by
broadcast; the official LM refuses 127.x because no adapter owns it). Use the cab's LAN
address, or an address on a loopback adapter.

See `ReplayWatchCli` and the tests in `ReplayWatchTests`.
