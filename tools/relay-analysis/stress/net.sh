#!/bin/bash
# net.sh up N | down N   (sudo). Relay i: ns r$i (LAN 10.80.i.1, uplink 10.90.i.2); cabs: ns c$i (10.80.i.11-15).
# Every relay reaches the hub (SSH tunnel listener) at 10.99.0.1 on the box.
set -u
N=${2:-8}
if [ "$1" = up ]; then
  ip addr add 10.99.0.1/32 dev lo 2>/dev/null
  for i in $(seq 1 $N); do
    ip netns add r$i; ip netns add c$i
    ip link add ra$i type veth peer name ca$i; ip link set ra$i netns r$i; ip link set ca$i netns c$i
    ip -n r$i addr add 10.80.$i.1/24 broadcast 10.80.$i.255 dev ra$i
    for k in 11 12 13 14 15; do ip -n c$i addr add 10.80.$i.$k/24 broadcast 10.80.$i.255 dev ca$i; done
    ip link add uh$i type veth peer name up$i; ip link set up$i netns r$i
    ip addr add 10.90.$i.1/30 dev uh$i; ip link set uh$i up
    ip -n r$i addr add 10.90.$i.2/30 dev up$i
    for n in r$i c$i; do ip -n $n link set lo up; done
    ip -n r$i link set ra$i up; ip -n r$i link set up$i up; ip -n c$i link set ca$i up
    ip -n r$i route add 10.99.0.1/32 via 10.90.$i.1
  done
else
  for i in $(seq 1 $N); do ip netns del r$i 2>/dev/null; ip netns del c$i 2>/dev/null; ip link del uh$i 2>/dev/null; done
  ip addr del 10.99.0.1/32 dev lo 2>/dev/null
fi
true
