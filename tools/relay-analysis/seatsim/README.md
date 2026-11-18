# Seat-protection simulation

`sim.py BIN_DIR OUT_DIR [s1 s2 s4 s5 s7 s8 s9 s10 s11 s12]` runs a hub on the box (10.99.0.1:48299) and
relays in network namespaces r1..r5 with simulated cabs (`../stresscab.py`) in c1..c5
(`../stress/net.sh up 5` first, `net.sh down 5` after). Every process is tracked and stopped by its
exact PID. Needs `tok/hub.token` (`relay-token`), `tok/friends.code` and `lms.json` (arena: shared 16,
duo: shared 2, friends: private) under /workspace/seatsim. S8 runs the launcher's Core seat browser
(a small harness, not in this repo) against the live hub.

Scenarios: S1 two cabs on one LAN on one seat; S2 two homes racing for a shared seat (6 rounds,
alternating who starts first); S3/S4/S6 refused cab retrying, the 60 s hold edge, relay back after
the hold; S5 relay restart within the hold; S7 hub restart (graceful and kill -9) with a seat held;
S9 private LM with a wrong and an expired code; S10 full LM; S11 join/leave and relay restart churn;
S12 two homes with the same relay name and the same cab LAN address.

Nov 2026 run: the pre-fix build failed S7 (hub restart freed a held seat to another home), S11
(duplicate "(reconnecting)" entries on one seat) and S12 (the twin knocked the playing cab off:
6 status replies missed); the fixed build passes all 39 checks.
