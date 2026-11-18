#!/usr/bin/env python3
"""TCP impairment proxy (the box kernel has no netem). impair.py LISTEN_IP:PORT TARGET_IP:PORT CONF
CONF holds "delay_ms jitter_ms loss_pct [stall]": extra RTT (half each way, order kept, like TCP),
loss emulated as a 200-400 ms retransmit stall on that chunk (head-of-line, as TCP does), and
"stall" freezes both directions until removed. Re-read every second."""
import asyncio, random, sys, time, os
lip, lp = sys.argv[1].split(':'); tip, tp = sys.argv[2].split(':'); conf = sys.argv[3]
cfg = dict(d=0, j=0, l=0.0, stall=False)
def load():
    try:
        f = open(conf).read().split()
        cfg.update(d=int(f[0]), j=int(f[1]), l=float(f[2]), stall='stall' in f)
    except Exception: cfg.update(d=0, j=0, l=0.0, stall=False)
async def reloader():
    while True: load(); await asyncio.sleep(1)
async def pipe(r, w):
    q = asyncio.Queue(); last = [0.0]
    async def sender():
        while True:
            at, data = await q.get()
            if data is None: break
            while cfg['stall']: await asyncio.sleep(0.05)
            dt = at - time.monotonic()
            if dt > 0: await asyncio.sleep(dt)
            w.write(data); await w.drain()
        w.close()
    t = asyncio.create_task(sender())
    try:
        while True:
            data = await r.read(65536)
            if not data: break
            extra = cfg['d'] / 2000 + random.uniform(0, cfg['j'] / 2000)
            if cfg['l'] and random.random() < cfg['l'] / 100: extra += random.uniform(0.2, 0.4)
            at = max(last[0], time.monotonic() + extra); last[0] = at
            await q.put((at, data))
    except Exception: pass
    await q.put((0, None)); await t
async def handle(cr, cw):
    try: ur, uw = await asyncio.open_connection(tip, int(tp))
    except Exception: cw.close(); return
    await asyncio.gather(pipe(cr, uw), pipe(ur, cw), return_exceptions=True)
async def main():
    load(); asyncio.create_task(reloader())
    s = await asyncio.start_server(handle, lip, int(lp))
    async with s: await s.serve_forever()
asyncio.run(main())
