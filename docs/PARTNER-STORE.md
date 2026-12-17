# Partner stores (Route Battle and partner play across homes)

Added 2026-12-16. Off unless the hub's `lms.json` turns it on.

Route Battle picks its partner in the store (the LM), never through the online matchmaker, so two players at
different homes could only team up when both were on the same shared LM. A partner store is a store of two made just for one
pair of cards.

## How it works

1. Both players ask the server to play together (Friends -> Play together, or Find a Partner). When both have asked,
   the server gives each Client a store id (32 hex digits), the hub to use, and a hub pass whose `store` claim names
   the store. The pass is signed by the matchmaker like every card pass.
2. Each Client's relay joins LM `pair-<store>` on the hub with that pass. The hub makes the store on the first join,
   lets in only cards whose pass names that store, never lists it, and removes it when nobody is on it (after its
   first minute). At most `maxStores` are open at once.
3. A partner store is shared (cabs on both relays are in one store) and holds two cabs.
4. **Stand-in addresses.** Each cab is told the other home's cab is at `198.18.<seat>.<last byte of its LAN address>`
   (`198.18.0.0/15` is set aside for network tests, so it is never a real address on a home network). The last byte
   stays the same because the game builds a cab's terminal id from it; seats are unique in the store, so two cabs never get
   the same address. The hook's direct path (IPv6 / hole punch, coordinated by the server) carries the game; the
   stand-in address only names the peer. Cabs at the same home still see each other's LAN address.
5. **Clock lists.** The cabs probe each other's clock list before team select lists them. On a shared LM the relay
   now also sends its cab's own list to the hub; the hub hands it to the other relays (not back to the one it came
   from), and each relay keeps the other home's lists to answer its own cabs' probes locally.

## Turning it on (hub)

```json
{ "lms": [ ... ], "pairStores": { "enabled": true, "maxStores": 64 } }
```

Optional: `group` (store group) and `lmSettings` (same fields as an LM's). LM ids starting with `pair-` are kept for
partner stores and refused in `lms`.

## Refusals

A card whose pass names no store, or another store, is told "no LM called ..." (store ids can't be probed). With
`maxStores` reached: "this hub has no room for another partner store right now; try again in a minute".
