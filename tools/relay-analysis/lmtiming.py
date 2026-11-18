#!/usr/bin/env python3
"""Cab<->LM timing from our own captures (docs/RELAY.md, "Timing findings").

  lmtiming.py session TSV     real-LM session capture (frame, time, src, sport, dst, dport, hex)
  lmtiming.py log FILE...     stand-in capture-mode logs (RECV/SEND lines with hex)

Prints datagram rates, ping->pong turnaround, every reliable message with its ack time, and the
cab's resend behaviour. IP addresses are masked in the output. Captures are not in the repo.
"""
import sys, re, datetime, statistics
from lmrecords import records, ulg

def mask(ip): return 'x.x.x.' + ip.split('.')[-1] if ip.count('.') == 3 else ip

def load_tsv(path):
    rows = []
    for line in open(path):
        f = line.rstrip('\n').split('\t')
        rows.append(dict(t=float(f[1]), src=f[2], sp=int(f[3]), dst=f[4], dp=int(f[5]), d=bytes.fromhex(f[6])))
    return rows

LOG = re.compile(r'^(\S+) (RECV|SEND) lp=(\d+) (?:from|to)=([\d.]+):(\d+).*?len=(\d+).*?hex=([0-9A-F]+)')
def load_log(path):
    rows = []
    for line in open(path, errors='replace'):
        m = LOG.match(line)
        if not m: continue
        ts = datetime.datetime.fromisoformat(m.group(1)).timestamp()
        d = bytes.fromhex(m.group(7)); lp = int(m.group(3)); peer = m.group(4); pp = int(m.group(5))
        rows.append(dict(t=ts, src=peer, sp=pp, dst='lm', dp=lp, d=d) if m.group(2) == 'RECV' else dict(t=ts, src='lm', sp=lp, dst=peer, dp=pp, d=d))
    return rows

def side(r): return 'cab' if r['dp'] == 48000 else 'lm'

def pct(v, p): v = sorted(v); return v[min(len(v) - 1, int(len(v) * p))]

def reliable(rows):
    sends, acks, info = {}, {'cab': [], 'lm': []}, {}
    for r in rows:
        if 49000 in (r['sp'], r['dp']): continue
        s = side(r)
        for x in records(r['d']):
            if x['t'] in ('c4', 'c0'):
                k = (s, x['seq']); sends.setdefault(k, []).append(r['t'])
                if k not in info:
                    if x['t'] == 'c0': info[k] = 'k%d fragments of %d B' % (x['kind'], x['tot'])
                    elif x['kind'] == 4: info[k] = 'k4 clock %d B' % len(x['p'])
                    else: i, f = ulg(x['p']); info[k] = 'k%d %s %s f%s %d B' % (x['kind'], 'ctl' if x['kind'] == 0 else 'ULG', i, f, len(x['p']))
            if x['t'] == 'c1.1': acks[s].append((r['t'], x['ack']))
    return sends, acks, info

def session(path):
    rows = [r for r in load_tsv(path) if 49000 not in (r['sp'], r['dp'])]
    for name in ('cab', 'lm'):
        ts = [r['t'] for r in rows if side(r) == name]
        g = [b - a for a, b in zip(ts, ts[1:])]
        print('%-3s datagrams %d, interval ms p50 %.1f p99 %.1f max %.1f' % (name, len(ts), 1000 * pct(g, .5), 1000 * pct(g, .99), 1000 * max(g)))
    sent, rtt = {'cab': {}, 'lm': {}}, {'cab': [], 'lm': []}
    for r in rows:
        s = side(r); o = 'lm' if s == 'cab' else 'cab'
        for x in records(r['d']):
            if x['t'] != 'c1.5': continue
            if x['ping']: sent[s].setdefault(x['ctr'], r['t'])
            elif x['ctr'] in sent[o]: rtt[o].append(r['t'] - sent[o].pop(x['ctr']))
    for k, v in rtt.items():
        print('%-3s ping -> peer pong ms: p50 %.1f p90 %.1f max %.1f' % (k, 1000 * pct(v, .5), 1000 * pct(v, .9), 1000 * max(v)))
    sends, acks, info = reliable(rows)
    t0 = min(v[0] for v in sends.values())
    print('\n   t(s)  dir seq  message                         ack(ms)  sends')
    for k in sorted(sends, key=lambda k: sends[k][0]):
        s, seq = k; o = 'lm' if s == 'cab' else 'cab'
        a = next((t for t, n in acks[o] if n >= seq and t >= sends[k][0]), None)
        print('%7.3f  %-3s %-4d %-32s %7s  %d' % (sends[k][0] - t0, s, seq, info[k], '%.1f' % (1000 * (a - sends[k][0])) if a else '-', len(sends[k])))

def logs(paths):
    for p in paths:
        rows = load_log(p)
        cab = [r for r in rows if r['src'] != 'lm' and r['dp'] == 48000]
        if not cab: continue
        sends, _, info = reliable(rows)
        print('== %s: %d cab datagrams over %.1f s' % (p.split('/')[-1], len(cab), cab[-1]['t'] - cab[0]['t']))
        for k, ts in sorted(sends.items(), key=lambda kv: kv[1][0]):
            if k[0] != 'cab' or len(ts) < 10: continue
            g = [b - a for a, b in zip(ts, ts[1:]) if b - a < 1]
            print('   seq %-3d %-30s sent %4d times over %5.1f s, resend every %.0f ms' % (k[1], info[k], len(ts), ts[-1] - ts[0], 1000 * statistics.median(g)))

if __name__ == '__main__':
    if len(sys.argv) < 3: print(__doc__); sys.exit(1)
    session(sys.argv[2]) if sys.argv[1] == 'session' else logs(sys.argv[2:])
