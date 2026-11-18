#!/bin/bash
# 20-min soak with the e030564 build (5 relays, 13 cabs), then hub kill -9 and relay kill -9 checks.
cd /workspace/stress; source lib.sh
SSH="ssh -i $HOME/.ssh/exvs2_vps -o BatchMode=yes -o ConnectTimeout=10 ${EXVS2_STRESS_HOST:?set EXVS2_STRESS_HOST=user@host}"; HD=/root/exvs2-relay-test/0.3.2
T0=$(date +%s); ev() { echo "$(date +%H:%M:%S) T+$(( $(date +%s) - T0 ))s $*" | tee -a logs/events.log; }
at() { while [ $(( $(date +%s) - T0 )) -lt $1 ]; do
  if ! kill -0 $(cat pids/tunnel) 2>/dev/null; then ev "TUNNEL DIED; restarting"
    nohup ssh -i $HOME/.ssh/exvs2_vps -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=15 -o ServerAliveCountMax=20 -N -L 10.99.0.1:48100:127.0.0.1:48100 ${EXVS2_STRESS_HOST:?set EXVS2_STRESS_HOST=user@host} >> logs/tunnel.out 2>&1 &
    echo $! > pids/tunnel; fi; sleep 2; done; }
declare -A IMP=( [1]="0 0 0" [2]="50 0 0" [4]="80 0 1" [5]="100 20 3" [6]="300 0 0" )
R="1 2 4 5 6"; DUR=1500
for i in $R; do start_impair $i "${IMP[$i]}"; done; sleep 1
for i in $R; do start_relay $i; done; sleep 4
ev "relays: $(for i in $R; do echo -n "r$i=$(cat pids/r$i) "; done)"
for i in $R; do for s in ${SEATS[$i]}; do start_cab $i $s $DUR; done; done
ev "13 cabs started; clean soak for 20 min"
at 1220; ev "soak over. HUB kill -9: $($SSH "kill -9 \$(cat $HD/hub.pid); sleep 0.5; [ -d /proc/\$(cat $HD/hub.pid) ] && echo alive || echo killed")"
at 1232; ev "HUB restart: $($SSH "cd $HD; nohup ./Exvs2LmStandin.Host hub --listen 127.0.0.1:48100 --relays-file relays.txt --lms-file lms.json --log-dir . --no-color >> hub2.out 2>&1 < /dev/null & echo \$! > $HD/hub.pid; sleep 1; cat $HD/hub.pid")"
at 1300; ev "relay r2 kill -9 (pid $(cat pids/r2))"; stop_relay 2 KILL
at 1310; ev "relay r2 restart"; start_relay 2; ev "r2 pid $(cat pids/r2)"
at $((DUR + 15)); ev "done"
