#!/bin/bash
# short check of the e030564 build: cabs up, hub kill -9 + restart (resync, in-flight replay), relay r2 kill -9 + restart (seat hold)
cd /workspace/stress; source lib.sh
SSH="ssh -i $HOME/.ssh/exvs2_vps -o BatchMode=yes -o ConnectTimeout=10 ${EXVS2_STRESS_HOST:?set EXVS2_STRESS_HOST=user@host}"; HD=/root/exvs2-relay-test/0.3.2
T0=$(date +%s); ev() { echo "$(date +%H:%M:%S) T+$(( $(date +%s) - T0 ))s $*" | tee -a logs/verify.log; }
at() { while [ $(( $(date +%s) - T0 )) -lt $1 ]; do sleep 1; done; }
for i in 1 2 4 5; do for s in ${SEATS[$i]}; do start_cab $i $s 240; done; done; ev "10 cabs started"
at 60; ev "HUB kill -9: $($SSH "kill -9 \$(cat $HD/hub.pid); sleep 0.5; [ -d /proc/\$(cat $HD/hub.pid) ] && echo alive || echo killed")"
at 70; ev "HUB restart: $($SSH "cd $HD; nohup ./Exvs2LmStandin.Host hub --listen 127.0.0.1:48100 --relays-file relays.txt --lms-file lms.json --log-dir . --no-color > hub3.out 2>&1 < /dev/null & echo \$! > $HD/hub.pid; sleep 1; cat $HD/hub.pid")"
at 120; ev "relay r2 kill -9 (pid $(cat pids/r2))"; stop_relay 2 KILL
at 128; ev "seats while r2 is down: $($B relay seats --hub 10.99.0.1:48100 --token-file tok/r1.token --relay-id r1 --lm casual | grep -E 'TAKEN|cabs' | tr '\n' ';')"
at 130; ev "relay r2 restart"; start_relay 2; ev "r2 pid $(cat pids/r2)"
at 150; ev "seats after r2 is back: $($B relay seats --hub 10.99.0.1:48100 --token-file tok/r1.token --relay-id r1 --lm casual | grep -E 'TAKEN|cabs' | tr '\n' ';')"
at 250; ev done
