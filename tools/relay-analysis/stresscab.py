#!/usr/bin/env python3
"""Long-running simulated cab for relay stress tests (soak, drops, restarts, seat collisions).

  stresscab.py CAB_IP SEAT DURATION_S [STATUS_EVERY_S] [OUT_JSON]

SEAT is 1-16 (session port 48000 + SEAT). Finds the LM by broadcast, connects, replays the cab side
of the masked real-LM fresh boot, inserts a synthetic test card, then sends a status (ULG 8) every
STATUS_EVERY_S seconds and records reply times. If the LM goes silent for 3 s it starts over
(discovery, connect, boot) and counts a reconnect. Prints one line per event and writes a JSON
summary. No real card data.
"""
import socket, sys, time, select, struct, json, threading, os
from lmrecords import records, ulg

cabip = sys.argv[1]; seat = int(sys.argv[2]); duration = float(sys.argv[3])
every = float(sys.argv[4]) if len(sys.argv) > 4 else 5.0
outp = sys.argv[5] if len(sys.argv) > 5 else None
index = seat - 1
FIX = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'fixtures', 'reallm-freshboot.json')
ev = json.load(open(FIX))['events']
CAB = {e['seq']: (e['kind'], bytes.fromhex(e['hex'])) for e in ev if e['dir'] == 'cab'}
T0 = time.time()
stats = dict(cab=cabip, seat=seat, boots=0, boot_fail=0, no_discovery=0, reconnects=0, status_ok=0, status_miss=0,
             lat=[], boot_ms=[], max_gap_ms=0, refused_windows=0, steps_fail={})

def log(msg): print('%7.1f %s s%d %s' % (time.time() - T0, cabip, seat, msg), flush=True)

def announce():
    h = bytearray(276); ip = socket.inet_aton(cabip)
    h[0:4] = b'\x33\xa0\x01\x00'; h[4:8] = ip; struct.pack_into('<H', h, 8, 49000); struct.pack_into('<I', h, 16, 276); struct.pack_into('<I', h, 20, 1)
    struct.pack_into('<HH', h, 24, 13, 30); h[28:32] = b'\x33\xa0\x01\x00'; struct.pack_into('<I', h, 48, 1); struct.pack_into('<HH', h, 56, 1, index)
    h[64:68] = ip; struct.pack_into('<H', h, 80, 48001 + index)
    return bytes(h)

class Session:
    def __init__(s, lmip):
        s.lmip = lmip; s.got = []; s.frags = {}; s.hi = 0; s.seen = set(); s.lock = threading.Lock(); s.stop = False; s.seq = 0
        s.last = time.time(); s.gap = 0.0; s.acc = None
        s.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        s.sock.bind((cabip, 48001 + index))
    def connect(s, timeout=3):
        t = time.time()
        while not s.acc and time.time() < t + timeout:
            s.sock.sendto(bytes.fromhex('c102000001000000'), (s.lmip, 48000))
            if select.select([s.sock], [], [], 0.016)[0]:
                data, a = s.sock.recvfrom(4000)
                for r in records(data):
                    if r['t'] == 'c1.3': s.acc = r
        if not s.acc: return False
        s.last = time.time()
        threading.Thread(target=s.rx, daemon=True).start(); threading.Thread(target=s.tx, daemon=True).start()
        return True
    def rx(s):
        while not s.stop:
            try:
                if not select.select([s.sock], [], [], 0.05)[0]: continue
                data, a = s.sock.recvfrom(65536)
            except OSError: return
            now = time.time()
            with s.lock: s.gap = max(s.gap, now - s.last); s.last = now
            for r in records(data):
                if r['t'] in ('c4', 'c0'):
                    with s.lock:
                        if r['seq'] in s.seen: continue
                        if r['t'] == 'c0':
                            f = s.frags.setdefault(r['seq'], {}); f[r['idx']] = r['p']
                            if len(f) < r['cnt']: continue
                            p = b''.join(f[i] for i in range(r['cnt']))
                        else: p = r['p']
                        s.seen.add(r['seq']); s.got.append((now, r['kind'], p))
                        while s.hi + 1 in s.seen: s.hi += 1
    def tx(s):
        c = 0
        while not s.stop:
            c += 1
            ack = struct.pack('<4sII', b'\xc1\x01\x00\x00', 1, s.hi); ping = struct.pack('<4sII4sB7s', b'\xc1\x05\x00\x00', 1, c, b'\0' * 4, 1, b'\0' * 7)
            try: s.sock.sendto(ack + ping, (s.lmip, 48000))
            except OSError: return
            time.sleep(1 / 60)
    def send(s, kind, p):
        s.seq += 1; s.sock.sendto(struct.pack('<4sIBBHII', b'\xc4\0\0\0', s.seq, 1, kind, 0, len(p), 1) + bytes(p), (s.lmip, 48000))
    def step(s, seqs, want, timeout=8, payloads=None):
        with s.lock: n0 = len(s.got)
        t = time.time()
        for q in (payloads or [CAB[x] for x in seqs]): s.send(q[0], q[1])
        while time.time() < t + timeout:
            with s.lock:
                if len(s.got) >= n0 + want: return (s.got[n0 + want - 1][0] - t) * 1000
            time.sleep(0.003)
        return None
    def dead(s, after=3.0):
        with s.lock: return time.time() - s.last > after
    def close(s):
        s.stop = True; time.sleep(0.1)
        try: s.sock.close()
        except OSError: pass

def discover(deadline):
    d = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); d.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1); d.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
    d.bind((cabip, 49000)); pkt = announce()
    try:
        while time.time() < deadline:
            d.sendto(pkt, ('255.255.255.255', 49000 + index)); d.sendto(pkt, ('255.255.255.255', 49000))
            t = time.time()
            while time.time() < t + 1:
                if select.select([d], [], [], 0.2)[0]:
                    data, a = d.recvfrom(2000)
                    if a[0] != cabip and len(data) == 276 and data[12] == 1: return socket.inet_ntoa(data[4:8])
            stats['no_discovery'] += 1
    finally: d.close()
    return None

def card():
    c = bytearray(80); struct.pack_into('<IHH', c, 0, 80, 11, 0); c[28:59] = ('TESTCARD%02d%s' % (seat, cabip.split('.')[-1])).encode().ljust(31, b'0')[:31]
    return (2, bytes(c))

end = T0 + duration
first = True
while time.time() < end:
    lmip = discover(end)
    if not lmip: break
    if not first: stats['reconnects'] += 1
    first = False
    s = Session(lmip)
    if not s.connect(): log('no accept'); s.close(); stats['boot_fail'] += 1; time.sleep(1); continue
    tb = time.time(); ok = True
    lmid = 0x00026440 | (int(lmip.split('.')[-1]) << 24)
    def fixlm(q):
        p = bytearray(q[1])
        if len(p) >= 16 and struct.unpack_from('<I', p, 12)[0] == 0xF5026440: struct.pack_into('<I', p, 12, lmid)
        return (q[0], bytes(p))
    for name, seqs, want, pl in (('hello', [1], 1, None), ('ctl13', [2], 3, None), ('ulg10-9', [3, 4, 5, 6, 7, 8], 5, None),
                                 ('clock', [9, 10], 2, [fixlm(CAB[9]), fixlm(CAB[10])]), ('ulg22', [11, 12, 13], 1, None),
                                 ('state', [15], 2, None), ('card', [], 2, [card()])):
        ms = s.step(seqs, want, payloads=pl)
        if ms is None:
            ok = False; stats['steps_fail'][name] = stats['steps_fail'].get(name, 0) + 1; log('boot step %s: no reply' % name); break
    if ok:
        stats['boots'] += 1; stats['boot_ms'].append(round((time.time() - tb) * 1000)); log('booted in %d ms (LM %s)' % (stats['boot_ms'][-1], lmip))
    else:
        stats['boot_fail'] += 1
    with s.lock: s.gap = 0
    while time.time() < end and ok:
        nxt = time.time() + every
        ms = s.step([15], 2, timeout=5)
        if ms is None: stats['status_miss'] += 1; log('status: no reply')
        else: stats['status_ok'] += 1; stats['lat'].append(round(ms, 1))
        if s.dead(): log('LM silent for 3 s: starting over'); break
        while time.time() < nxt and time.time() < end:
            if s.dead(): break
            time.sleep(0.05)
        if s.dead(): log('LM silent for 3 s: starting over'); break
    with s.lock: stats['max_gap_ms'] = max(stats['max_gap_ms'], round(s.gap * 1000))
    s.close()

lat = sorted(stats['lat'])
stats['lat_p50'] = lat[len(lat) // 2] if lat else None
stats['lat_p95'] = lat[int(len(lat) * 0.95)] if lat else None
stats['lat_max'] = lat[-1] if lat else None
del stats['lat']
log('done ' + json.dumps(stats))
if outp: json.dump(stats, open(outp, 'w'))
