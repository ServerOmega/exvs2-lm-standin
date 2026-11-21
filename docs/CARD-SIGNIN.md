# Card sign-in on a relay hub

Added 2026-11-20. A player who only has the master list address can join a hub's LM with their own card, without
being handed the hub's shared relay token. The token keeps working exactly as before (operators, older Clients).

## How it works

1. **The card's sign-in key.** Every card already has an owner key on the player's Client (derived from the card's
   access code and chip id, so it is the same on every PC and every server). The Client derives a P-256 key from it
   (`CardSignin.CardKey`). Its public key, hashed, is the card's *pass id* (22 characters). Nothing about the card's
   data, stats or leaderboard changes.
2. **A pass from the matchmaker.** The Client signs `exvs2-hub-pass-req-v1\n{passId}\n{ts}\n{nonce}` with the card key
   and POSTs `{card, ts, nonce, sig}` to the server's matchmaker (`POST /hub/pass`). The matchmaker checks the
   signature, the clock (±120 s), the nonce (no replays), its banned-card list, a per-address rate limit and a limit of
   new cards per address per day, then signs a short pass: `base64url(claims).base64url(ES256)` with claims
   `{v:1, iss, card, iat, exp}` (15 minutes by default, never more than 24 hours). The pass is not a secret by itself:
   it names one card and is useless without that card's key.
3. **The hub handshake (`EXLC`/`EXLK`).** The relay connects and sends an ECDH key and its relay id. The hub answers
   with its own ECDH key, its long-term identity public key and a signature over the transcript. The Client checks
   that key against the fingerprint it got from the master list (so a fake hub can't sit in the middle), then sends
   the pass, the card public key and a card signature over the transcript. The hub checks the pass (issuer it trusts,
   not expired, for this card) and the card signature, applies its limits, and either names the relay or refuses with
   a reason. Session keys come from the ECDH secret and the transcript, as on the token path.
4. **Seats.** The hub names a card relay `{relay id}#{first 6 of the pass id}` so nobody can pose as another card's
   relay. The newest connection of the same card wins (the older one is closed; its seats are held only when it came
   from the same address).

## Limits (hub)

| Setting | Default | Meaning |
|---|---|---|
| `maxCabsPerCard` | 2 | live cabs plus held seats for one card on this hub |
| `maxCardsPerIp` | 4 | different cards connected from one address |
| `maxCardRelays` | 32 | card relays at once on this hub |
| `handshakesPerIpPerMinute` | 12 | card handshakes per address (burst 6) |
| `bannedCards` | [] | pass ids the hub refuses |

The token path has none of these limits; it is the operator's way in.

## Turning it on (hub operator)

```
Exvs2LmStandin.Host hub --listen 0.0.0.0:48100 --token-file relay.token \
  --card-signin /etc/exvs2-hub/card-signin.json [--hub-key-file /etc/exvs2-hub/hub-identity.key]
```

`card-signin.json` lists the matchmakers whose passes the hub accepts:

```json
{
  "issuers": [
    { "url": "http://127.0.0.1:28080/hub/pass-key" },
    { "iss": "mm-ab12cd34", "publicKey": "<base64url SPKI from GET /hub/pass-key>" }
  ],
  "maxCabsPerCard": 2,
  "bannedCards": []
}
```

A `url` issuer is fetched at start and every 10 minutes (use https or loopback). The hub's identity key is made on
first start next to the file (owner-only) and the hub prints its fingerprint: put that fingerprint in the matchmaker's
`MasterServer.HubKey` so the master list carries it. Neither file is ever published; the master list carries only the
hub's host, port, the fingerprint and `cardSignin: true`.

## Player side

In Setup (step 3, master list) a server that shares its hub gets a "Join its hub with my card" button; in Settings →
LM, "Load hubs from master list". Both fill the hub host and port, the matchmaker address for passes and the hub key,
tick "Sign in with my card (no relay token needed)" and load the hub's LMs. The card used is the one signed in on
the Client's web page, or the Client's only card.
