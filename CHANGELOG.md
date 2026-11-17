# Changelog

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
- Tested with 4 cabs through the LA matchmaker (cards, a full match, results).

Known gaps: replays (ULG 24/25/26) are not answered; LM settings are a fixed template; 16 seats max.
