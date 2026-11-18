#!/bin/bash
# Full VPS stress round. Logs: logs/events.log; every PID started is in pids/.
cd /workspace/stress; source lib.sh
SSH="ssh -i $HOME/.ssh/exvs2_vps -o BatchMode=yes -o ConnectTimeout=10 ${EXVS2_STRESS_HOST:?set EXVS2_STRESS_HOST=user@host}"
HD=/root/exvs2-relay-test/0.3.2
T0=$(date +%s); ev() { echo "$(date +%H:%M:%S) T+$(( $(date +%s) - T0 ))s $*" | tee -a logs/events.log; }
at() { while [ $(( $(date +%s) - T0 )) -lt $1 ]; do sleep 1; done; }
hub_kill9() { $SSH "kill -9 \$(cat $HD/hub.pid); sleep 0.5; [ -d /proc/\$(cat $HD/hub.pid) ] && echo still-alive || echo killed"; }
hub_start() { $SSH "cd $HD; nohup ./Exvs2LmStandin.Host hub --listen 127.0.0.1:48100 --relays-file relays.txt --lms-file lms.json --log-dir . --no-color >> hub.out 2>&1 < /dev/null & echo \$! > $HD/hub.pid; sleep 1; ps -o pid=,args= -p \$(cat $HD/hub.pid)"; }
DUR=${DUR:-1900}
declare -A IMP=( [1]="0 0 0" [2]="50 0 0" [3]="150 30 0" [4]="80 0 1" [5]="100 20 3" [6]="300 0 0" [7]="20 0 5" [8]="0 0 0" )

ev "start: relays 1-8 with impairment proxies"
for i in 1 2 3 4 5 6 7 8; do start_impair $i "${IMP[$i]}"; done
sleep 1
for i in 1 2 3 4 5 6 7 8; do start_relay $i; done
sleep 4
ev "relay pids: $(for i in 1 2 3 4 5 6 7 8; do echo -n "r$i=$(cat pids/r$i 2>/dev/null) "; done)"
ev "start cabs (all at once: r4 and r5 both claim shared seat 2)"
for i in 1 2 3 4 5 6 7 8; do for s in ${SEATS[$i]}; do start_cab $i $s $DUR; done; done

at 30;  ev "same-LAN seat clash: second cab on r6 seat 1 (10.80.6.15) for 150 s"; start_cab 6 1 150 10.80.6.15
at 60;  ev "list-lms under load: 20 parallel loops for 60 s"
for k in $(seq 1 20); do ( end=$(( $(date +%s) + 60 )); while [ $(date +%s) -lt $end ]; do s=$(date +%s%N); out=$($B relay list-lms --hub 10.99.0.1:48100 --token-file tok/r1.token --relay-id r1 2>&1); rc=$?; echo "$(( ($(date +%s%N) - s) / 1000000 )) $rc $(echo "$out" | grep -c '^[a-z]')" >> logs/list-load.txt; done ) & done
wait_list() { while [ $(jobs -r | wc -l) -gt 0 ]; do sleep 1; done; }
at 125; ev "list load done: $(wc -l < logs/list-load.txt) calls"
at 150; ev "kill -9 relay r2 (pid $(cat pids/r2))"; stop_relay 2 KILL
at 160; ev "restart relay r2"; start_relay 2; ev "r2 pid $(cat pids/r2)"
at 240; ev "HUB kill -9: $(hub_kill9)"
at 255; ev "HUB restart: $(hub_start)"
at 330; ev "tunnel stall r4 (holder of shared seat 2) for 25 s"; echo "80 0 1 stall" > ctl/r4.conf
at 355; ev "r4 stall over"; echo "${IMP[4]}" > ctl/r4.conf
at 420; ev "HUB kill -9 + join code changed (r6's code expires): $(hub_kill9)"
$SSH "cd $HD; cp friends.code friends.code.orig; head -c 18 /dev/urandom | base64 | tr -d '/+=' > friends.code; chmod 600 friends.code"
at 430; ev "HUB restart with new code: $(hub_start)"
at 520; ev "HUB SIGTERM + original code back: $($SSH "kill -TERM \$(cat $HD/hub.pid); sleep 2; [ -d /proc/\$(cat $HD/hub.pid) ] && echo still-alive || echo stopped; cd $HD; mv friends.code.orig friends.code")"
at 525; ev "HUB restart: $(hub_start)"
at 600; ev "functional phase over; clean soak until T+$DUR"
at $((DUR + 20)); ev "soak over"
