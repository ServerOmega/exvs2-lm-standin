#!/usr/bin/env python3
"""Simulated cab for relay / stand-in tests on a test network (e.g. a network namespace).

  simcab.py CAB_IP [INDEX] [LINGER_S]

Broadcasts a cab announce, connects to whichever LM answers, keeps the 60 Hz link up, then
replays the cab side of the masked real-LM fresh boot (fixtures/reallm-freshboot.json) step by
step and prints how long each step's replies took. Ends with a synthetic card insert (no real
card data). Run it on a different IP than the LM.
"""
import socket,sys,time,select,struct,json,threading,os
from lmrecords import records,ulg
cabip=sys.argv[1]
index=int(sys.argv[2]) if len(sys.argv)>2 else 3
# Cab announce, layout from docs/PROTOCOL.md section 1a.
h=bytearray(276); ip=socket.inet_aton(cabip)
h[0:4]=b'\x33\xa0\x01\x00'; h[4:8]=ip; struct.pack_into('<H',h,8,49000); struct.pack_into('<I',h,16,276); struct.pack_into('<I',h,20,1)
struct.pack_into('<HH',h,24,13,30); h[28:32]=b'\x33\xa0\x01\x00'; struct.pack_into('<I',h,48,1); struct.pack_into('<HH',h,56,1,index)
h[64:68]=ip; struct.pack_into('<H',h,80,48001+index)
d=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); d.setsockopt(socket.SOL_SOCKET,socket.SO_REUSEADDR,1); d.setsockopt(socket.SOL_SOCKET,socket.SO_BROADCAST,1); d.bind((cabip,49000))
t0=time.time(); d.sendto(bytes(h),('255.255.255.255',49000)); rep=None
while time.time()<t0+3 and not rep:
    if select.select([d],[],[],0.2)[0]:
        data,a=d.recvfrom(2000)
        if a[0]!=cabip and len(data)==276 and data[12]==1: rep=(a,data)
assert rep, 'no discovery reply'
lmip=socket.inet_ntoa(rep[1][4:8])
print('discovery reply from %s, LM IP in payload %s, after %.0f ms'%(rep[0][0],lmip,(time.time()-t0)*1000))
port=48000+1+int.from_bytes(h[58:60],'little')
s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); s.bind((cabip,port))
acc=None; t1=time.time()
while not acc and time.time()<t1+3:
    s.sendto(bytes.fromhex('c102000001000000'),(lmip,48000))
    if select.select([s],[],[],0.016)[0]:
        data,a=s.recvfrom(4000)
        for r in records(data):
            if r['t']=='c1.3': acc=r
print('accept: cab address as seen %s:%d tail %d, after %.0f ms'%(acc['ip'],acc['port'],acc['tail'],(time.time()-t1)*1000))
got=[]; frags={}; hi=[0]; lock=threading.Lock(); stop=[False]; seen=set()
def rx():
    while not stop[0]:
        if not select.select([s],[],[],0.05)[0]: continue
        data,a=s.recvfrom(65536)
        for r in records(data):
            if r['t'] in('c4','c0'):
                with lock:
                    if r['seq'] in seen: continue
                    if r['t']=='c0':
                        f=frags.setdefault(r['seq'],{}); f[r['idx']]=r['p']
                        if len(f)<r['cnt']: continue
                        p=b''.join(f[i] for i in range(r['cnt']))
                    else: p=r['p']
                    seen.add(r['seq']); got.append((time.time(),r['kind'],p))
                    while hi[0]+1 in seen: hi[0]+=1
def tx():
    c=0
    while not stop[0]:
        c+=1
        ack=struct.pack('<4sII',b'\xc1\x01\x00\x00',1,hi[0]); ping=struct.pack('<4sII4sB7s',b'\xc1\x05\x00\x00',1,c,b'\0'*4,1,b'\0'*7)
        s.sendto(ack+ping,(lmip,48000)); time.sleep(1/60)
threading.Thread(target=rx,daemon=True).start(); threading.Thread(target=tx,daemon=True).start()
ev=json.load(open(os.path.join(os.path.dirname(os.path.abspath(__file__)),'..','..','fixtures','reallm-freshboot.json')))['events']
cab={e['seq']:(e['kind'],bytearray(bytes.fromhex(e['hex']))) for e in ev if e['dir']=='cab'}
lmid=0x00026440|(int(lmip.split('.')[-1])<<24)
for k in (9,10):
    p=cab[k][1]
    if struct.unpack_from('<I',p,12)[0]==0xF5026440: struct.pack_into('<I',p,12,lmid)
seq=[0]
def send(kind,p):
    seq[0]+=1; s.sendto(struct.pack('<4sIBBHII',b'\xc4\0\0\0',seq[0],1,kind,0,len(p),1)+bytes(p),(lmip,48000))
def step(name,seqs,want):
    n0=len(got); t=time.time()
    for q in seqs: send(cab[q][0],cab[q][1])
    while len(got)<n0+want and time.time()<t+5: time.sleep(0.002)
    new=got[n0:]; ms=(new[-1][0]-t)*1000 if new else -1
    ids=['k%d:%s'%(k, '%d/%d'%ulg(p) if k!=4 else len(p)) for _,k,p in new]
    print('%-22s replies %d/%d in %.0f ms  %s'%(name,len(new),want,ms,' '.join(ids)))
    return new
step('ctl 2 hello',[1],1)
step('ctl 13',[2],3)
step('ULG 10/16/17/9',[3,4,5,6,7,8],5)
step('clock x2',[9,10],2)
r=step('ULG 22',[11,12,13],1)
if r: print('  ULG 22 reply LM IP = %s'%socket.inet_ntoa(r[0][2][16:20]))
step('ULG 8 state',[15],2)
card=bytearray(80); struct.pack_into('<IHH',card,0,80,11,0); card[28:59]=b'TESTCARD0000000000000000000000'[:31].ljust(31,b'0')
n0=len(got); t=time.time(); send(2,card)
while len(got)<n0+2 and time.time()<t+5: time.sleep(0.002)
print('%-22s replies %d/2 in %.0f ms'%('ULG 11 card (test)',len(got)-n0,((got[-1][0]-t)*1000) if len(got)>n0 else -1))
time.sleep(float(sys.argv[3]) if len(sys.argv)>3 else 0.5)
stop[0]=True
