# Relay stress harness (box side)

Simulated relays and cabs in Linux network namespaces against a hub reached through an SSH tunnel
(`10.99.0.1:48100` on the box -> `127.0.0.1:48100` on the VPS). No firewall change, no service.

- `net.sh up|down N` - namespaces r1..rN (relay LAN 10.80.i.1, uplink 10.90.i.2) and c1..cN (cabs 10.80.i.11-15).
- `impair.py` - userspace TCP impairment proxy per relay (the box kernel has no netem): extra RTT,
  jitter, loss emulated as 200-400 ms head-of-line stalls, and `stall` to freeze the tunnel.
- `lib.sh` - start/stop relays, cabs and proxies; records exact PIDs in `pids/` (never kill by pattern).
- `run.sh` - full matrix (8 relays, 19 cabs): shared fan-out, seat clashes, full LM, wrong/expired
  code, restricted token, list-lms load, relay kill -9, hub kill -9/restart, tunnel stall, soak.
- `soak.sh` / `verify.sh` - 20-min soak and the post-fix restart / seat-hold check.
- `monitor.sh` - hub RSS / CPU ticks / threads / fds and matchmaker pid every 30 s.
Tokens live in `tok/` (mode 700) and are deleted after a run.
