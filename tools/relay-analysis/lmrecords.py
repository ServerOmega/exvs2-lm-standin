import struct
def u32(b,o): return struct.unpack_from('<I',b,o)[0]
def records(d):
    i=0; out=[]
    while i<len(d):
        t=d[i]; s=d[i+1] if i+1<len(d) else 0
        if t==0xc4 and len(d)-i>=20:
            seq=u32(d,i+4); ch=d[i+8]; kind=d[i+9]; ln=u32(d,i+12)
            p=d[i+20:i+20+ln]; out.append(dict(t='c4',seq=seq,ch=ch,kind=kind,p=p)); i+=20+ln
        elif t==0xc0 and len(d)-i>=36:
            seq=u32(d,i+4); ch=d[i+8]; kind=d[i+9]; idx=u32(d,i+12); cnt=u32(d,i+16); tot=u32(d,i+20); fl=u32(d,i+24)
            p=d[i+36:i+36+fl]; out.append(dict(t='c0',seq=seq,ch=ch,kind=kind,idx=idx,cnt=cnt,tot=tot,p=p)); i+=36+fl
        elif t==0xc1:
            L={1:12,2:8,3:36,5:24}.get(s)
            if not L: out.append(dict(t='?',raw=d[i:])); break
            r=d[i:i+L]; rec=dict(t='c1.%d'%s,ch=u32(r,4))
            if s==1: rec['ack']=u32(r,8)
            if s==5: rec['ctr']=u32(r,8); rec['ping']=r[16]!=0; rec['echo']=bytes(r[17:24])
            if s==3: rec['ip']='.'.join(map(str,r[12:16])); rec['port']=struct.unpack_from('<H',r,28)[0]; rec['tail']=u32(r,32)
            out.append(rec); i+=L
        elif t==0xff: out.append(dict(t='ff')); i+=8
        else: out.append(dict(t='?',raw=d[i:])); break
    return out
def ulg(p):
    if len(p)>=8: return struct.unpack_from('<HH',p,4)
    return (None,None)
def load_tsv(path):
    rows=[]
    for line in open(path):
        f=line.rstrip('\n').split('\t')
        rows.append(dict(t=float(f[1]),src=f[2],sp=int(f[3]),dst=f[4],dp=int(f[5]),d=bytes.fromhex(f[6])))
    return rows
