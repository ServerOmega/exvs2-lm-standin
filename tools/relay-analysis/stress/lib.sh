# source me. Records every PID it starts in pids/ (never kill by pattern).
B=/workspace/lm-standin-publish/0.3.2-relay-test/linux-x64/Exvs2LmStandin.Host
S=/workspace/stress; CABPY=/workspace/projects/exvs2-lm-standin/tools/relay-analysis/stresscab.py
mkdir -p $S/pids $S/logs
declare -A LM=( [1]=main [2]=casual [3]=casual [4]=shared [5]=shared [6]=friends [7]=friends [8]=main )
declare -A SEATS=( [1]="1 2 3 4" [2]="1 2 3" [3]="1 2 3" [4]="1 2" [5]="2 3" [6]="1 2" [7]="1" [8]="1" )
declare -A CODE=( [6]=$S/tok/friends.code [7]=$S/tok/wrong.code )
# Relay i runs as box inside ns r$i; the real program PID is found as the child of the sudo/ns wrapper.
start_relay() { local i=$1; local extra=""; [ -n "${CODE[$i]:-}" ] && extra="--lm-code-file ${CODE[$i]}"
  mkdir -p $S/logs/r$i
  sudo ip netns exec r$i sudo -u box setsid $B relay --hub 10.90.$i.1:48100 --token-file $S/tok/r$i.token --relay-id r$i --listen 10.80.$i.1 --lm ${LM[$i]} $extra --log-dir $S/logs/r$i --no-color >> $S/logs/r$i.out 2>&1 < /dev/null &
  sleep 0.7
  # exact pid: the Exvs2LmStandin.Host process whose netns is r$i
  for p in $(pidof Exvs2LmStandin.Host); do [ "$(sudo ip netns identify $p)" = "r$i" ] && echo $p > $S/pids/r$i; done
}
stop_relay() { local sig=${2:-TERM}; [ -f $S/pids/r$1 ] && sudo kill -$sig $(cat $S/pids/r$1) 2>/dev/null; rm -f $S/pids/r$1; }
start_cab() { local i=$1 seat=$2 dur=$3 ip=${4:-10.80.$1.$((10+$2))}; local tag=r$i-s$seat-${ip##*.}
  sudo ip netns exec c$i sudo -u box python3 $CABPY $ip $seat $dur ${EVERY:-5} $S/logs/cab-$tag.json >> $S/logs/cab-$tag.out 2>&1 < /dev/null &
  echo $! > $S/pids/cab-$tag   # pid of the sudo wrapper; the cab exits on its own after dur
}
start_impair() { local i=$1; echo "${2:-0 0 0}" > $S/ctl/r$i.conf
  nohup python3 $S/impair.py 10.90.$i.1:48100 10.99.0.1:48100 $S/ctl/r$i.conf > $S/logs/impair-r$i.out 2>&1 &
  echo $! > $S/pids/impair-r$i; }
