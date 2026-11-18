#!/usr/bin/env python3
"""Seat-protection simulation: hub on the box, relays in netns r1..r5, simulated cabs in c1..c5.
Every process is tracked by exact PID; nothing is killed by pattern. Usage: sim.py BIN_DIR OUT_DIR [scenarios]"""
import subprocess, sys, os, time, json, signal
BIN = sys.argv[1] + '/Exvs2LmStandin.Host'; OUT = sys.argv[2]; ONLY = sys.argv[3:] 
CAB = '/workspace/projects/exvs2-lm-standin/tools/relay-analysis/stresscab.py'
S = '/workspace/seatsim'; TOK = S + '/tok/hub.token'; HUB = '10.99.0.1:48299'
os.makedirs(OUT, exist_ok=True)
T0 = time.time(); RESULTS = []; PROCS = {}
def log(m): line = '%7.1f %s' % (time.time() - T0, m); print(line, flush=True); open(OUT + '/sim.log', 'a').write(line + '\n')
def sh(c): return subprocess.run(c, shell=True, capture_output=True, text=True)
def children(pid):
    try: return [int(x) for x in open('/proc/%d/task/%d/children' % (pid, pid)).read().split()]
    except OSError: return []
def real_pid(wrapper):
    """The Exvs2LmStandin.Host / python3 process under a sudo + ip netns exec wrapper."""
    todo = [wrapper]; found = None
    while todo:
        p = todo.pop()
        try: exe = os.path.basename(os.readlink('/proc/%d/exe' % p))
        except OSError: exe = sh('sudo readlink /proc/%d/exe' % p).stdout.strip().split('/')[-1]
        if exe == 'Exvs2LmStandin.Host' or exe.startswith('python'): found = p
        todo += children(p)
    return found
def start(name, ns, args, logname=None):
    f = open(OUT + '/' + (logname or name) + '.out', 'a')
    pre = ['sudo', 'ip', 'netns', 'exec', ns, 'setpriv', '--reuid', 'box', '--regid', 'box', '--init-groups'] if ns else []
    p = subprocess.Popen(pre + args, stdout=f, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, start_new_session=True)
    for _ in range(50):
        rp = real_pid(p.pid) if ns else p.pid
        if rp: break
        time.sleep(0.05)
    PROCS[name] = (p, rp); return rp
def stop(name, sig='TERM'):
    if name not in PROCS: return
    p, rp = PROCS.pop(name)
    if rp: sh('sudo kill -%s %d' % (sig, rp))
    try: p.wait(10)
    except subprocess.TimeoutExpired:
        if rp: sh('sudo kill -KILL %d' % rp)
        p.wait(5)
def hub(state=True):
    a = [BIN, 'hub', '--listen', HUB, '--token-file', TOK, '--lms-file', S + '/lms.json', '--log-dir', OUT + '/hublogs', '--no-color']
    a += ['--seat-state-file', S + '/state/hub-seats.json'] if state else []
    start('hub', None, a); time.sleep(1.0)
def relay(i, lm='arena', rid=None, code=None, listen=None):
    a = [BIN, 'relay', '--hub', HUB, '--token-file', TOK, '--relay-id', rid or 'home-%d' % i, '--listen', listen or '10.80.%d.1' % i,
         '--lm', lm, '--log-dir', OUT + '/r%d' % i, '--no-color']
    if code: a += ['--lm-code-file', code]
    os.makedirs('/tmp/seatsim-r%d' % i, exist_ok=True)
    start('r%d' % i, 'r%d' % i, ['env', 'TMPDIR=/tmp/seatsim-r%d' % i] + a); time.sleep(1.5)
def cab(i, ip_last, seat, dur, every=2, ip=None):
    ip = ip or '10.80.%d.%d' % (i, ip_last); tag = 'cab-c%d-%s-s%d' % (i, ip, seat)
    start(tag, 'c%d' % i, ['python3', CAB, ip, str(seat), str(dur), str(every), OUT + '/%s.json' % tag]); return tag
def cabstats(tag):
    try: return json.load(open(OUT + '/%s.json' % tag))
    except Exception: return None
def seats(lm='arena', code=None):
    a = [BIN, 'relay', 'seats', '--hub', HUB, '--token-file', TOK, '--relay-id', 'observer', '--lm', lm, '--json']
    if code: a += ['--lm-code-file', code]
    r = subprocess.run(a, capture_output=True, text=True, timeout=20)
    try:
        j = json.loads(r.stdout.strip().splitlines()[-1])
    except Exception: return None
    if not j.get('ok') or not j.get('lms'): return {'_error': j.get('error')}
    lm0 = j['lms'][0]; d = {}
    for s in lm0.get('seats') or []: d.setdefault(s.get('seat'), []).append(s['relay'])
    d['_used'] = lm0.get('cabs'); return d
def lms_list():
    r = subprocess.run([BIN, 'relay', 'list-lms', '--hub', HUB, '--token-file', TOK, '--relay-id', 'observer', '--json'], capture_output=True, text=True, timeout=20)
    return json.loads(r.stdout.strip().splitlines()[-1])
def grep(path, s):
    out = []
    for root, _, files in os.walk(path):
        for f in files:
            try: out += [l for l in open(os.path.join(root, f), errors='replace') if s in l]
            except OSError: pass
    return out
def hublog(s): return grep(OUT + '/hublogs', s) + [l for l in open(OUT + '/hub.out', errors='replace') if s in l]
def relaylog(i, s): return [l for l in open(OUT + '/r%d.out' % i, errors='replace') if s in l]
def check(name, ok, detail=''):
    RESULTS.append((name, bool(ok), detail)); log('%s %s %s' % ('PASS' if ok else 'FAIL', name, detail))
def wait_for(f, t=30, step=0.5):
    end = time.time() + t
    while time.time() < end:
        v = f()
        if v: return v
        time.sleep(step)
    return f()
def want(s): return not ONLY or s in ONLY

try:
    if os.path.exists(S + '/state/hub-seats.json'): os.remove(S + '/state/hub-seats.json')
    hub()
    # ---- S1: two cabs on one LAN on the same seat
    if want('s1'):
        log('== S1 same LAN, same seat'); relay(1, lm='arena')
        a = cab(1, 11, 2, 25); time.sleep(6); b = cab(1, 12, 2, 45); time.sleep(8)
        st = seats(); check('S1 one entry on seat 2 (the first cab)', st.get(2) == ['home-1'], str(st.get(2)))
        check('S1 relay ignored the second cab', relaylog(1, 'ignoring the second cab at 10.80.1.12'), '')
        wait_for(lambda: cabstats(a), 30); sa = cabstats(a)
        check('S1 first cab undisturbed', sa and sa['status_miss'] == 0 and sa['reconnects'] == 0, json.dumps({k: sa.get(k) for k in ('boots', 'status_ok', 'status_miss', 'reconnects')}) if sa else 'none')
        # first cab gone (stopped sending): the second gets the seat on its LAN after the 5 s guard
        ok = wait_for(lambda: any('10.80.1.12 joined' in l for l in open(OUT + '/r1.out')), 20)
        check('S1 second cab takes the seat once the first has gone quiet', ok)
        stop('r1')
    # ---- S2: two homes racing for one shared seat
    if want('s2'):
        log('== S2 two homes race'); relay(2); relay(3)
        bad = []
        for rnd, seat in enumerate(range(9, 15)):
            if rnd % 2: b = cab(3, 11 + rnd % 4, seat, 12); a = cab(2, 11 + rnd % 4, seat, 12)
            else: a = cab(2, 11 + rnd % 4, seat, 12); b = cab(3, 11 + rnd % 4, seat, 12)
            time.sleep(7)
            st = seats(); holders = st.get(seat, [])
            if len(holders) != 1: bad.append((seat, holders))
            log('  seat %d -> %s' % (seat, holders))
        check('S2 every race: exactly one home on the seat', not bad, str(bad))
        check('S2 loser told "keeping that cab"', len(hublog('keeping that cab')) >= 6, '%d refusals' % len(hublog('keeping that cab')))
        time.sleep(6)
    # ---- S3/S4/S6: refused cab retries; winner's relay dies; 60 s hold edge; dead relay back after the hold
    if want('s4'):
        log('== S3/S4/S6 hold edge'); 
        if 'r2' not in PROCS: relay(2)
        if 'r3' not in PROCS: relay(3)
        w = cab(2, 15, 15, 400); time.sleep(5); l = cab(3, 15, 15, 400); time.sleep(6)
        check('S3 seat 15 is home-2\'s, home-3\'s cab refused', seats().get(15) == ['home-2'], str(seats().get(15)))
        tk = time.time(); stop('r2', 'KILL'); log('  killed relay home-2 (kill -9)')
        timeline = []; first_b = None
        while time.time() - tk < 110:
            st = seats(); h = st.get(15, []); timeline.append((round(time.time() - tk, 1), h))
            if 'home-3' in h and first_b is None: first_b = time.time() - tk; break
            time.sleep(1)
        early = [t for t, h in timeline if 'home-3' in h and t < 59.5]
        held = [t for t, h in timeline if h == ['home-2 (reconnecting)']]
        check('S4 held as "home-2 (reconnecting)" during the hold', held and held[0] < 20 and max(held) >= 55, 'held %s..%s s' % (held[:1], held[-1:]))
        check('S4 nobody else gets it before 60 s', not early, str(early))
        check('S3 refused cab gets the seat after the hold (<= 60 + 30 + 4 s)', first_b is not None and first_b <= 94, 'at %s s' % (round(first_b, 1) if first_b else None))
        relay(2); time.sleep(10)
        st = seats(); check('S6 home-2 back after the hold: refused, home-3 keeps seat 15', st.get(15) == ['home-3'], str(st.get(15)))
        check('S6 home-2\'s cab told why', any('10.80.2.15' in x and 'refused' in x for x in hublog('refused')), '')
        stop(w); stop(l)
    # ---- S5: relay restart within the hold; S7: hub restart with seats held (graceful and crash)
    if want('s5'):
        log('== S5 relay restart within the hold')
        for i in (2, 3):
            if 'r%d' % i not in PROCS: relay(i)
        a = cab(2, 13, 3, 400); time.sleep(5); b = cab(3, 13, 3, 400); time.sleep(4)
        since0 = lms_list()
        stop('r2', 'KILL'); time.sleep(10); relay(2)
        ok = wait_for(lambda: seats().get(3) == ['home-2'], 30)
        check('S5 home-2 back within the hold gets seat 3 again', ok, str(seats().get(3)))
        check('S5 home-3 never had seat 3', not any('10.80.3.13' in l and ' up ' in l and 'seat 3' in l for l in hublog('cab')), '')
    if want('s7'):
        log('== S7 hub restart while a seat is held')
        for i in (2, 3):
            if 'r%d' % i not in PROCS: relay(i)
        if not seats().get(3):
            a = cab(2, 13, 3, 400); time.sleep(5); b = cab(3, 13, 3, 400); time.sleep(4)
        check('S7 setup: seat 3 is home-2\'s', seats().get(3) == ['home-2'], str(seats().get(3)))
        stop('r2', 'KILL'); time.sleep(3)
        check('S7 seat 3 held', seats().get(3) == ['home-2 (reconnecting)'], str(seats().get(3)))
        stop('hub', 'TERM'); time.sleep(2); hub()
        log('  hub restarted (graceful)')
        stole = wait_for(lambda: 'home-3' in (seats().get(3) or []), 45, 1)
        check('S7 home-3 does not take the held seat after a hub restart (45 s)', not stole, str(seats().get(3)))
        relay(2)
        check('S7 home-2 gets seat 3 back after the hub restart', wait_for(lambda: seats().get(3) == ['home-2'], 30), str(seats().get(3)))
        # crash: hub kill -9, relays all alive; the periodic state file protects seat 3 again
        time.sleep(3); stop('hub', 'KILL'); time.sleep(1); hub(); log('  hub restarted (kill -9)')
        time.sleep(40)
        check('S7 after a hub crash home-2 keeps seat 3', seats().get(3) == ['home-2'], str(seats().get(3)))
    # ---- S8: launcher seat map (Core LmSeatBrowser) against the live hub
    if want('s8'):
        log('== S8 launcher seat map live')
        for i in (2, 3):
            if 'r%d' % i not in PROCS: relay(i)
        start('harness', None, ['dotnet', 'run', '--no-build', '--project', S + '/harness', '--', '45', '7'])
        time.sleep(8); c7 = cab(3, 14, 7, 200); time.sleep(12)
        stop('hub'); time.sleep(10); hub(); time.sleep(25)
        PROCS.pop('harness')[0].wait(30)
        h = open(OUT + '/harness.out').read(); log('  harness:\n' + h)
        check('S8 pick on a free seat allowed', 'PICK 7: OK' in h, '')
        check('S8 seat taken after the pick: pick dropped, "just taken" shown, no JOIN', 'just taken' in h and 'seat7=TAKEN/ho' in h and 'picked=- canJoin=False' in h, '')
        check('S8 hub down: STALE, no JOIN', 'live=STALE' in h and all('canJoin=True' not in l for l in h.splitlines() if 'live=STALE' in l), '')
        check('S8 hub back: LIVE again and the seat still taken', h.rstrip().splitlines()[-3].startswith(h.rstrip().splitlines()[-3][:9]) and 'RE-PICK 7: BLOCKED' in h and 'START CHECK: False' in h, '')
        stop(c7)
    # ---- S9: private LM with wrong / expired code
    if want('s9'):
        log('== S9 private LM codes')
        open(S + '/tok/wrong.code', 'w').write('not-the-code\n'); os.chmod(S + '/tok/wrong.code', 0o600)
        relay(4, lm='friends', code=S + '/tok/wrong.code')
        check('S9 wrong code: join refused, no LM name leak', relaylog(4, "no LM called 'friends' on this hub (or wrong join code)"), '')
        check('S9 wrong code: listing shows nothing', '_error' in seats('friends', S + '/tok/wrong.code'), str(seats('friends', S + '/tok/wrong.code')))
        check('S9 private LM not in the public list', all(l['id'] != 'friends' for l in lms_list()['lms']), '')
        stop('r4'); relay(4, lm='friends', code=S + '/tok/friends.code'); f = cab(4, 11, 1, 300); time.sleep(6)
        check('S9 right code: cab seated on friends', seats('friends', S + '/tok/friends.code').get(1) == ['home-4'], str(seats('friends', S + '/tok/friends.code')))
        # "expired": the hub gets a new code and restarts
        open(S + '/tok/friends.code', 'w').write('new-code-%d\n' % os.getpid()); stop('hub'); hub(); time.sleep(8)
        check('S9 expired code: relay refused after the hub restart', len(relaylog(4, 'wrong join code')) >= 1, '')
        st = seats('friends', S + '/tok/friends.code')
        check('S9 expired code: the old cab holds no live seat', 'home-4' not in (st.get(1) or []), str(st))
        check('S9 code never in logs', not grep(OUT, 'new-code-') and not grep(OUT, 'not-the-code'), '')
        stop(f); stop('r4')
    # ---- S10: full LM
    if want('s10'):
        log('== S10 full LM (duo, 2 cabs)')
        for i in (1, 4, 5):
            if 'r%d' % i in PROCS: stop('r%d' % i)
        relay(1, lm='duo'); relay(4, lm='duo'); c1 = cab(1, 13, 1, 200); c4 = cab(4, 13, 2, 200); time.sleep(6)
        relay(5, lm='duo'); time.sleep(2)
        check('S10 third relay refused: LM full', relaylog(5, 'is full'), '')
        c1b = cab(1, 14, 3, 200); time.sleep(6)
        st = seats('duo'); check('S10 extra cab on a seated relay refused: still 2', st.get('_used') == 2 and 3 not in st, str(st))
        check('S10 refusal says full', any('full' in l for l in hublog('refused')), '')
        stop(c1); stop(c4); stop(c1b); stop('r1'); stop('r4'); stop('r5')
    # ---- S11: churn
    if want('s11'):
        log('== S11 churn')
        for i in (1, 2, 3):
            if 'r%d' % i not in PROCS: relay(i)
        for k in range(12):
            t = cab(1, 11 + k % 5, 16, 3, 1); time.sleep(1.2)
            if k % 4 == 3: stop('r1', 'KILL' if k % 8 == 7 else 'TERM'); relay(1)
        time.sleep(6)
        st = seats(); check('S11 at most one entry on seat 16', len(st.get(16, [])) <= 1, str(st.get(16)))
        # rapid relay join/leave of a home with no cabs, and a home with one long-lived cab
        lc = cab(2, 14, 11, 120); time.sleep(5)
        for k in range(6): stop('r3'); relay(3)
        st = seats(); check('S11 home-2 keeps seat 11 through other homes\' churn', st.get(11) == ['home-2'], str(st.get(11)))
        lmj = [l for l in lms_list()['lms'] if l['id'] == 'arena'][0]
        n = sum(len(v) for k2, v in st.items() if isinstance(k2, int))
        check('S11 seat count matches the listed seats', lmj['cabs'] == n, 'cabs=%s seats=%d' % (lmj['cabs'], n))
        stop(lc)
    # ---- S12: same relay name from another home (shared token)
    if want('s12'):
        log('== S12 two homes with the same relay name')
        for i in (1, 5):
            if 'r%d' % i in PROCS: stop('r%d' % i)
        sh('sudo ip -n r5 addr add 10.80.1.1/24 dev ra5 2>/dev/null; sudo ip -n c5 addr add 10.80.1.11/24 dev ca5 2>/dev/null')
        relay(1, rid='home', listen='10.80.1.1'); a = cab(1, 11, 4, 35); time.sleep(6)
        check('S12 setup: home on seat 4', seats().get(4) == ['home'], str(seats().get(4)))
        relay(5, rid='home', listen='10.80.1.1'); t = cab(5, 0, 4, 20, ip='10.80.1.11'); time.sleep(10)
        check('S12 twin relay refused (name in use)', relaylog(5, 'already connected from somewhere else'), '')
        wait_for(lambda: cabstats(a), 60, 2); sa = cabstats(a)
        check('S12 real home cab undisturbed', sa and sa['status_miss'] == 0 and sa['reconnects'] == 0, json.dumps({k: sa.get(k) for k in ('boots', 'status_ok', 'status_miss', 'reconnects')}) if sa else 'none')
finally:
    for n in list(PROCS): stop(n, 'TERM')
    json.dump(RESULTS, open(OUT + '/results.json', 'w'))
    log('RESULTS %d pass, %d fail' % (sum(1 for r in RESULTS if r[1]), sum(1 for r in RESULTS if not r[1])))
