#!/bin/bash
# Every 30 s: hub pid, RSS MB, CPU% (since last sample), threads, fds, sockets; matchmaker pid/RSS. Writes logs/monitor.tsv
out=/workspace/stress/logs/monitor.tsv
echo -e "time\thub_pid\trss_kb\tcpu_ticks\tthreads\tfds\tmm_pid\tmm_rss_kb\tload1\tmem_avail_mb" > $out
while true; do
  ssh -i ~/.ssh/exvs2_vps -o BatchMode=yes -o ConnectTimeout=8 ${EXVS2_STRESS_HOST:?set EXVS2_STRESS_HOST=user@host} 'p=$(cat /root/exvs2-relay-test/0.3.2/hub.pid 2>/dev/null); if [ -n "$p" ] && [ -d /proc/$p ]; then rss=$(awk "/VmRSS/{print \$2}" /proc/$p/status); thr=$(awk "/Threads/{print \$2}" /proc/$p/status); t=$(awk "{print \$14+\$15}" /proc/$p/stat); fd=$(ls /proc/$p/fd | wc -l); else rss=-; thr=-; t=-; fd=-; fi; mm=$(ps -o rss= -p 54451 2>/dev/null | tr -d " "); [ -n "$mm" ] && mmp=54451 || mmp=GONE; echo -e "$(date -u +%H:%M:%S)\t$p\t$rss\t$t\t$thr\t$fd\t$mmp\t$mm\t$(cut -d" " -f1 /proc/loadavg)\t$(awk "/MemAvailable/{print int(\$2/1024)}" /proc/meminfo)"' >> $out 2>/dev/null
  sleep 30
done
