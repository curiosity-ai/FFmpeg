"""Writes streams for decoders without a public sample: synthetic.py OUTDIR GROUP [CONV]

Each output line on stdout is: file name, input options, number of frames that the reference has to decode at least.
The payload is pseudo-random where every bit pattern is valid; ScreenPressor and Interplay ACM get a real encoder.
CONV (group imm5) is a directory with a.avi (H.264) and b.avi (HEVC), whose packets are wrapped.
Used by tests/SharpFF.Tests/GeneratedStreamTests.cs.
"""
import struct,random,sys,os
OUT=sys.argv[1]; GROUP=sys.argv[2]
def noise(n,s=1): return random.Random(s).randbytes(n)
def L16(*v): return b''.join(struct.pack('<H',x&0xffff) for x in v)
def L32(*v): return b''.join(struct.pack('<I',x&0xffffffff) for x in v)
def B16(*v): return b''.join(struct.pack('>H',x&0xffff) for x in v)
def B32(*v): return b''.join(struct.pack('>I',x&0xffffffff) for x in v)
def B(*v): return bytes(x&255 for x in v)
def chunk(t,d): return t.encode('latin1')+L32(len(d))+d+(b'\0' if len(d)&1 else b'')
def avi(tag,w,h,bits,frames,extra=b'',keys=None):
    strh=b'vids'+tag.encode()+L32(0,0,0,1,10,0,len(frames),1<<20,-1,0)+L16(0,0,w,h)
    strf=L32(40+len(extra),w,h)+L16(1,bits)+tag.encode()+L32(w*h*bits//8,0,0,0,0)+extra
    strl=chunk('LIST',b'strl'+chunk('strh',strh)+chunk('strf',strf))
    avih=L32(100000,0,0,0x10,len(frames),0,1,1<<20,w,h,0,0,0,0)
    movi=b'movi'; idx=b''
    for i,f in enumerate(frames):
        idx+=b'00dc'+L32(0x10 if keys is None or keys(i) else 0,len(movi),len(f)); movi+=chunk('00dc',f)
    return chunk('RIFF',b'AVI '+chunk('LIST',b'hdrl'+chunk('avih',avih)+strl)+chunk('LIST',movi)+chunk('idx1',idx))
def wav(ch,rate,align,bits,data,extra=b'',tag=0x1234):
    return chunk('RIFF',b'WAVE'+chunk('fmt ',L16(tag,ch)+L32(rate,rate*align)+L16(align,bits,len(extra))+extra)+chunk('data',data))
# cpia
def cpia(i,w=64,h=48):
    o=B(0x19,0x68)+bytes(15)+B(0,0)+bytes(9)+B(i%3!=0,0)+bytes(34); r=random.Random(i)
    for y in range(h):
        d=b''; x=0
        while x<w:
            if i%3 and r.random()<.4: k=min(r.randrange(1,20)*2,w-x); d+=B(k<<1|1); x+=k
            elif y&1: d+=B(r.randrange(128)*2); x+=1
            else: d+=B(*[r.randrange(128)*2 for _ in range(4)]); x+=2
        d+=B(0xfd); o+=L16(len(d))+d
    return o
# cdtoons
def sprite(w,h,r):
    o=b''
    for y in range(h):
        d=b''; x=0
        while x<w:
            k=min(r.randrange(1,30),w-x); x+=k
            d+=(B(k-1)+r.randbytes(k)) if r.random()<.5 else B(0x80|k-1,r.choice([0,r.randrange(256)]))
        o+=B16(len(d))+d
    return o
def toons(i):
    r=random.Random(i); refs=b''; n=6; new=b''; cnt=0
    if i==0:
        new+=B16(20,0)+B32(14+1536)+B16(0,1000,0)+r.randbytes(1536); cnt+=1
    for k in range(3):
        w,h=r.randrange(5,40),r.randrange(4,30); d=B16(h,w)+bytes(10)+sprite(w,h,r)
        new+=B16(30+(i*3+k)%200,0)+B32(14+len(d))+B16(i,i+4,0)+d; cnt+=1
    if i>0: refs+=B16(0,0,0,0,0)
    for k in range(5 if i else 3):
        refs+=B16(30+(i*3+2-k)%200,r.randrange(-10,40),r.randrange(-20,50),0,60)
    tail=b''
    if i%5==4:
        for k in range(2):
            w,h=20,10; d=sprite(w,h,r); tail+=B16(k*20-5,k*17-6)+B32(0)+B32(len(d)+8)+B16(w,h)+B32(0)+d
        tail=b'Diff'+B32(0)+B16(2)+bytes(8)+tail
    tail=b'Junk'+B32(12)+bytes(4)+tail if i%2 else tail
    head=B16(9,i)+B16(0)+B(0,i*9)+bytes(20)+B16(cnt,48+len(refs))+bytes(2)+B(len(refs)//10,0)+B16(20)+B(0)+bytes(5)
    return head.ljust(48,b'\0')+refs+new+tail
# agm
def bitsle(l): # (value,n)
    a=0;p=0
    for v,n in l: a|=v<<p;p+=n
    return a.to_bytes((p+7)//8,'little')
def agm(tag,i):
    w,h=64,48; s=noise(4000,i)
    if tag=='AGM4' or tag=='AGM5':
        if i%3==0: b=noise(w*h*3,i)
        else:
            b=b''; r=random.Random(i)
            for k in range(200): b+=(L32(0x77000000|r.randrange(30)) if r.random()<.5 else b'')+r.randbytes(4)
        return L32(0,len(b)+4)+L32(0)+b
    sz=[3000,800,800]
    b=L32(w if i%2 else -w,h,i*7%101,*sz)+noise(sum(sz),i)
    if i%4<2: return L32(0,len(b))+b+(b'' )
    m=8*len(b)
    if i%4==2: q=[(len(b),32),(0,1),(0,1)]+[(8,4)]*256
    else: q=[(len(b),32),(1,1),(1,1),(7,3)]+[(k,5) for k in (7,9,8,8,8,8,8,8)]+[(0 if j<32 else 1 if j<96 else 2,3) for j in range(256)]
    return L32(1,0)+bitsle(q)+noise(m//8+400,i)
def mvdv(i):
    w,h=64,48; nv=[200,256,400,512][i%4]; r=random.Random(i); intra=i%3==0
    b=L16(nv,intra)
    n=w//2*h//2; 
    if not intra: b+=L32(n)+r.randbytes((w>>2)*(h>>2)>>3)
    b+=r.randbytes(nv*12)
    if nv>256: b+=bytes(r.randbytes((n+7*(not intra))//8)) if nv==512 else bytes((n+7*(not intra))//8)
    b+=bytes(r.randrange(min(nv,256)) for _ in range(n))
    if i%2: return bytes(8)+L32(1)+b
    o=b''
    while len(b)%16: b+=b'\0'
    for k in range(0,len(b),16): o+=L16(0)+b[k:k+16]
    return bytes(8)+L32(0)+o
def lz(i): # matches
    r=random.Random(i); o=b''; n=0
    while n<9000:
        op=0; d=b''
        for q in range(16):
            if n>700 and r.random()<.5: s=r.randrange(1,600); l=r.randrange(16); op|=1<<q; d+=B(s>>8<<4|l,s); n+=l+3
            else: d+=B(r.randrange(200)) if n>3 else [B(200),B(0),B(1),B(0)][n]; n+=1
        o+=L16(op)+d
    return bytes(8)+L32(0)+o
# cri
def cri(model,w,h,i,comp=None):
    d=noise(w*h*2+64,i)
    o=L32(1,4)+b'DVCC'+L32(100,20,w,h,model,1,0)+L32(101,4,0)+L32(105,1)+B(i&1)+L32(106,2)+B(i&2,0)+L32(107,4)+struct.pack('<f',24.0)+L32(999,3)+b'abc'
    if comp:
        t=comp; o+=L32(102,12)+b'cintel_craw\0'+L32(119,32)+b''.join(struct.pack('<Q',len(x)) for x in t); d=b''.join(t)
    return o+L32(103,len(d))+d+bytes(9)
def ljpeg(w,h,seed):
    """Lossless JPEG of 16 bits, one component, with random differences."""
    dht=B(0xff,0xc4)+B16(2+17+17)+B(0)+B(0,0,0,15,1,1)+bytes(10)+B(*range(17))
    sof=B(0xff,0xc3)+B16(11)+B(16)+B16(h,w)+B(1,1,0x11,0); sos=B(0xff,0xda)+B16(8)+B(1,1,0,1,0,0)
    r=random.Random(seed); a=n=0
    for _ in range(w*h):
        k=r.randrange(17); c,l=(k,4) if k<15 else (30,5) if k==15 else (62,6); e=k
        a=(a<<l|c)<<e|r.randrange(1<<e); n+=l+e
    p=-n%8; d=(a<<p|(1<<p)-1).to_bytes((n+p)//8,'big')
    return B(0xff,0xd8)+dht+sof+sos+d.replace(b'\xff',b'\xff\0')+B(0xff,0xd9)
def xpm(cpp,n):
    r=random.Random(cpp); al=[chr(c) for c in range(35,91)]; ks=[]
    for k in range(n): 
        q='';v=k
        for _ in range(cpp): q+=al[v%len(al)]; v//=len(al)
        ks.append(q)
    col=['None','red','#%06x'%r.randrange(1<<24),'#%03x'%r.randrange(4096),'LightGoldenrodYellow','#%012x'%r.randrange(1<<48),'gray','nosuch']
    s='/* XPM */\nstatic char *a[] = {\n"33 17 %d %d",\n'%(n,cpp)
    for k in range(n): s+='"%s c %s",\n'%(ks[k],col[k] if k<8 else '#%06x'%r.randrange(1<<24))
    for y in range(17): s+='"'+''.join(r.choice(ks) for _ in range(33))+'",\n'
    return (s+'};\n').encode()
def pcd(res):
    r=random.Random(res); o=bytearray(noise(786432,3)); o[0x800:0x807]=b'PCD_IPI'; o[0x48]=1
    if res==2: return bytes(o+bytes(100))
    def part(o,w,h,start):
        tab=B(15)+b''.join(B(3)+B16(k<<12)+B([0,1,2,3,5,9,17,40,255,254,253,250,240,220,4,128][k]) for k in range(16)) # last code 1111 is never used
        while len(o)<start: o+=b'\0'
        o+=tab*3; p=(len(o)+2047)&~0x3ff; o+=bytes(p-len(o))
        for y in list(range(0,60))+[h-2]:
            for t in (0,2,3):
                if t and y&1: continue
                n=w>>(1 if t else 0)
                o+=B(0xff,0xff,0xfe)+B16((t<<13|y)<<1)+bytes(r.randrange(15)<<4|r.randrange(15) for _ in range(n//2))+b'\0'
        o+=B(0xff,0xff,0xfe)+B16(0x1fff<<1)+bytes(8)
        return o
    o=part(o,1536,1024,0xc2000)
    if res==4: 
        e=len(o)-8; s=(e+0x6000+2047)&~0x7ff
        o=part(o,3072,2048,s)
    return bytes(o+bytes(4000))
def lebits(l):
    a=0;p=0
    for v,n in l: a|=(v&((1<<n)-1))<<p; p+=n
    return a.to_bytes((p+7)//8,'little')
# interplay ACM
def acm(seed,ch,nblk,level=4,rows=16):
    r=random.Random(seed); o=[]
    trees={17:(2,1,[1]),18:(1,1,None),20:(2,2,None),21:(1,2,None),23:(3,2,None),24:(2,2,None),26:(2,3,None),27:(1,3,None)}
    for b in range(nblk):
        o+=[(r.choice([0,3,8,12]),4),(r.randrange(65536),16)]; left=230*8
        for c in range(1<<level):
            f=r.choice([0,3,4,5,6,17,18,19,20,21,22,23,24,26,27,29]+([12] if left>1500 else []))
            o.append((f,5)); i=0; n0=len(o)
            while i<rows:
                R=r.random()<.5
                if f==0: break
                if f<17: o.append((r.randrange(1<<f),f)); i+=1
                elif f==19: o.append((r.randrange(27),5)); i+=3
                elif f==22: o.append((r.randrange(125),7)); i+=3
                elif f==29: o.append((r.randrange(121),7)); i+=2
                elif f in(17,20,23,26):
                    if R: o.append((0,1)); i+=2
                    elif r.random()<.3: o.append((1,2)); i+=1
                    elif f==17: o.append((3|r.randrange(2)<<2,3)); i+=1
                    elif f==20: o.append((3|r.randrange(4)<<2,4)); i+=1
                    elif f==26: o.append((3|r.randrange(8)<<2,5)); i+=1
                    elif r.random()<.5: o.append((3|r.randrange(2)<<3,4)); i+=1
                    else: o.append((7|r.randrange(4)<<3,5)); i+=1
                else:
                    if R: o.append((0,1))
                    elif f==18: o.append((1|r.randrange(2)<<1,2))
                    elif f==21: o.append((1|r.randrange(4)<<1,3))
                    elif f==27: o.append((1|r.randrange(8)<<1,4))
                    elif r.random()<.5: o.append((1|r.randrange(2)<<2,3))
                    else: o.append((3|r.randrange(4)<<2,4))
                    i+=1
            left-=sum(n for _,n in o[n0:])
    return wav(ch,22050,64,16,lebits(o)+bytes(300),L32(0x01032897,0)+L16(ch,22050)+L16(rows<<4|level))
# rw2
def rw2(v,w=64,h=48):
    r=random.Random(v); e=[]; heap=b''; N=40; base=8+2+12*N+4
    st=[40,24]; 
    def big(tag,cnt,d):
        nonlocal heap
        d=d.ljust(cnt,b'\0')[:cnt]; e.append((tag,7,cnt,base+len(heap))); heap+=d+(b'\0' if cnt&1 else b'')
    def sh(tag,val): e.append((tag,3,1,val))
    for t,x in ((2,w),(3,h),(4,4),(5,6),(6,h-4),(7,w-2),(9,1+v%4),(10,14),(14,15000),(15,15000),(16,15000),(28,500),(29,512),(30,501),(36,600),(37,256),(38,400),(45,8)): sh(t,x)
    big(0x39,26,L16(6)+(L32(0x0,0,0,0x11,0x2,0) if v==2 else L32(*[0]*6)))
    big(0x3a,26,L16(6)+(b''.join(L16(0,p) for p in ([0,1000,4000,8000,12000,16000] if v==2 else [0,65535,65535,65535,65535,65535]))))
    sh(0x3b,16383)
    for k in range(4): sh(0x3c+k,2048+k*10)
    # 17 codes: 15 of 4 bits, 2 of 5; the sizes of large differences get the long ones
    codes=[(4,k) for k in range(15)]+[(5,30),(5,31)]
    big(0x40,70,L16(17)+b''.join(L16(*c) for c in codes)); big(0x41,36,L16(17)+L16(*[(k//5 if v==1 else 0) for k in range(17)])); sh(0x42,2)
    off=[4096,4096+2*w*h*3]; sz=[2*w*h*3*8-64]*2
    big(0x44,50,L16(2)+L32(*off)); big(0x45,50,L16(2)+L32(0,st[0])); big(0x46,50,L16(2)+L32(*sz)); big(0x47,26,L16(2)+L16(*st)); big(0x48,26,L16(2)+L16(h,h))
    if v==3: sh(0x112,6)
    e+= [(0x10f,2,4,int.from_bytes(b'abc\0','little'))]
    e.sort(); o=b'IIU\0'+L32(8)+L16(len(e))+b''.join(L16(a,b)+L32(c,d) for a,b,c,d in e)+L32(0)
    o=o.ljust(base,b'\0')+heap; o=o.ljust(4096,b'\0')
    return o+noise(4*w*h*3,v)
# prores raw
def praw(i,w=104,h=40):
    r=random.Random(i); al=i%5; fl=(i&1)|al<<1|(i>>1&1)<<4
    hd=B(0,1)+b'peac'+B16(w,h)+B(0,0,0,0)+B16(0,60000)+struct.pack('>ff',1.5,1.25)+struct.pack('>9f',*[.5]*9)+struct.pack('>f',1.0)+B16(5600,fl)
    if fl&1: hd+=bytes(r.randrange(1,40) for _ in range(64))
    if fl>>4&1: hd+=B16(0,300,900,2500,5000,9000,20000,40000)
    hd=hd.ljust(60,b'\0'); t=(w+15)//16; n=(t>>al)+bin(t&((1<<al)-1)).count('1'); n*=(h+15)//16; tiles=[]
    for k in range(n):
        s=[r.randrange(2,400) for _ in range(4)]; tiles.append(B(8<<3,r.randrange(1,60))+B16(*s[:3])+r.randbytes(sum(s)))
    b=b'prrf'+B16(len(hd)+2)+hd+B16(*[len(x) for x in tiles])+b''.join(tiles)+B32(8)+b'eomd'+bytes(9)
    return B32(len(b)+4)+b
# ScreenPressor: the models of scpr.c and scpr3.c, driven by an encoder
class V12:
    def __init__(s,ver): s.ver=ver; s.reset()
    def reset(s):
        s.m={}
    def start(s): s.low=0; s.range=0xffffffff; s.shifts=0
    def put(s,cum,f,tot):
        if s.ver==1:
            t=s.range*cum//tot; s.low+=t+1; s.range=(s.range*(f+cum)//tot-(t+1))&0xffffffff
        else:
            s.range//=tot; s.low+=cum*s.range; s.range*=f
        while s.range<1<<24: s.low<<=8; s.range=s.range<<8&0xffffffff; s.shifts+=1
    def val(s,name,n,step,c):
        m=s.m.setdefault(name,[1]*n); tot=sum(m); s.put(sum(m[:c]),m[c],tot); m[c]+=step
        if tot+step>1<<16: s.m[name]=[(x>>1)+1 for x in m]
        return c
    def unit(s,i,ctx,r,pal): return s.val((i,ctx),256,400,r.choice(pal))
    def end(s): return s.low.to_bytes(4+s.shifts,'big')+bytes(4)
class Tab:
    def __init__(t,n):
        b=4096//n; t.n=n; t.f=[b]*n; t.c=[b*i for i in range(n)]; t.k=[b-(b>>1)]*n
    def use(t,c):
        r=(t.f[c],t.c[c]); t.k[c]+=16
        if sum(t.k)+16>4096:
            t.f=t.k[:]; a=0
            for i in range(t.n): t.c[i]=a; a+=t.f[i]
            t.k=[e-(e>>1) for e in t.f]
        return r
    def find(t,code):
        r=t.n-1
        while t.c[r]>code: r-=1
        return r
class PM:
    def __init__(m): m.type=0; m.sy=[]; m.f=[]
    # each returns (value,a,b)
    def rescale45(m): m.f=[x-(x>>1) for x in m.f]; return 256-len(m.f)+sum(m.f)
    def add(m,i,v,mx):
        if len(m.sy)==mx: return False
        m.sy.insert(i,v); m.f.insert(i,50)
        if m.maxpos>=i: m.maxpos+=1
        m.tot+=50
        if m.tot+50>4096: m.tot=m.rescale45()
        return True
    def ad45(m,code,mx):
        d=0; e=m.tot
        while e<=2048: e<<=1; d+=1
        mp=m.maxpos; code>>=d; keep=m.f[mp]; m.f[mp]+=(4096-e)>>d; g=e=0
        for q in range(len(m.sy)):
            f=m.sy[q]; p=e+f-g; k=m.f[q]
            if code<p:
                v=code-e+g; m.f[mp]=keep; return m.add(q,v,mx),v,1<<d,code<<d
            if p+k>code:
                e+=f-g; m.f[mp]=keep; m.f[q]+=50; m.tot+=50
                if q!=mp and m.f[q]>m.f[mp]: m.maxpos=q
                if m.tot+50>4096: m.tot=m.rescale45()
                return True,f,k<<d,e<<d
            e+=f-g+k; g=f+1
        m.f[mp]=keep; v=g+code-e
        return m.add(len(m.sy),v,mx),v,1<<d,code<<d
    def raw(m,v):
        if m.type==0: m.type=1; m.sy=[v]; return
        if m.type==1:
            if v in m.sy:
                n=len(m.sy); m.sy.sort(); m.f=[100 if x==v else 50 for x in m.sy]; m.maxpos=m.sy.index(v)
                m.tot=256-n+sum(m.f); m.type=4 if n<=4 else 5; return
            m.sy.append(v)
            if len(m.sy)>14: m.type=2
        elif m.type==2:
            if v in m.sy: m.to6(v,32 if len(m.sy)<=32 else 64); return
            m.sy.append(v)
            if len(m.sy)>64: m.type=3
        else:
            if v in m.sy: m.to7(v)
            elif len(m.sy)<256: m.sy.append(v)
    def to6(m,value,ln):
        c=len(m.sy); d=256-c+64*c+64; e=0
        while d<=2048: d<<=1; e+=1
        m.sy.sort(); g=q=d=0; F=[];K=[]
        for f,k in enumerate(m.sy):
            g+=k-q
            if k==value: d=f; q=128
            else: q=64
            F.append((q<<e,g<<e)); K.append((q<<e)-((q<<e)>>1)); g+=q; q=k+1
        m.type=6; m.ln=ln; m.fs=e; m.F=F; m.K=K; m.calc()
        if d>0:
            for l in (m.F,m.K,m.sy): l[0],l[d]=l[d],l[0]
    def calc(m): m.tot=((256-len(m.sy))<<(m.fs-1 if m.fs else 0))+sum(m.K)
    def resdec(m):
        a=1<<(m.fs-1 if m.fs else 0); c=[a]*256
        for s,k in zip(m.sy,m.K): c[s]=k
        cum=[];t=0
        for x in c: cum.append(t); t+=x
        if m.fs: m.fs-=1
        a=(256-len(m.sy))<<(m.fs-1 if m.fs else 0)
        m.K=[k-(k>>1) for k in m.K]; m.F=[(c[s],cum[s]) for s in m.sy]; m.tot=a+sum(m.K)
    def incr(m,a):
        b=25<<m.fs; m.K[a]+=b; m.tot+=b
        if a>0 and m.K[a]>m.K[a-1]:
            for l in (m.F,m.K,m.sy): l[a],l[a-1]=l[a-1],l[a]
        if m.tot+b>4096: m.resdec()
    def ad6(m,code):
        c=d=e=0
        for g in range(len(m.sy)):
            k,p=m.F[g]
            if p<=code:
                if p+k>code:
                    v=m.sy[g]; m.incr(g); return v,k,p
                if p>=d: c=k; d=p; e=m.sy[g]
        g=1<<m.fs
        if c>0: f=(code-(d+c))>>m.fs; q=f+e+1; f=d+c+(f<<m.fs)
        else: q=code>>m.fs; f=q<<m.fs
        n=len(m.sy)
        if n>=40 or n>=m.ln:
            if m.ln==64: m.to7b(); return q,g,f
            m.ln*=2
            assert not(n>=40)
        m.sy.append(q); m.F.append((g,f)); m.K.append(g-(g>>1)); m.incr(n); return q,g,f
    def settab(m,F,K):
        t=Tab(256); t.f=F; t.k=K; a=0
        for i in range(256): t.c[i]=a; a+=F[i]
        m.t=t; m.type=7
    def to7(m,v):
        F=[1]*256;K=[1]*256; c=len(m.sy); d=(4096-(256-c))//(c+1); e=d-(d>>1)
        for q in m.sy: F[q]=d; K[q]=e
        F[v]+=d; K[v]+=16; m.settab(F,K)
    def to7b(m):
        c=1<<m.fs; F=[c]*256;K=[c-(c>>1)]*256
        for s,(a,b),k in zip(m.sy,m.F,m.K): F[s]=a;K[s]=k
        m.settab(F,K)
    def to5(m,v):
        i=len([x for x in m.sy if x<v]); m.sy.insert(i,v); m.f.insert(i,50); m.tot=256-len(m.f)+sum(m.f); m.type=5; m.maxpos=0
    def to6b(m,value):
        c=len(m.sy); d=256-c+sum(m.f); e=0
        while d<=2048: d<<=1; e+=1
        q=d=0;F=[];K=[]
        for p,fr in zip(m.sy,m.f): d+=p-q; k=fr<<e; F.append((k,d<<e)); K.append(k-(k>>1)); d+=fr; q=p+1
        o=1<<e; d=0
        if value>0:
            b=[(s,F[i]) for i,s in enumerate(m.sy) if s<value]
            if b: s,(g,f)=b[-1]; d=f+g+((value-s-1)<<e)
            else: d=value<<e
        F.append((o,d)); K.append(o-(o>>1)+(25<<e)); m.sy.append(value); m.F=F;m.K=K;m.fs=e;m.ln=32;m.type=6
        # cnts[32] holds only this count here
        m.tot=25<<e
        if 2*m.tot>4096: m.resdec()
        m.calc(); n=len(m.sy)
        for c in range(n-1):
            for g in range(c+1,n):
                if m.F[g][0]>m.F[c][0]:
                    for l in (m.F,m.K,m.sy): l[c],l[g]=l[g],l[c]
class V3:
    def __init__(s,ver): s.reset()
    def reset(s): s.m={}; s.types=[0]*8
    def start(s): s.ev=[]
    def val(s,name,n,step,c):
        t=s.m.setdefault(name,Tab(n)); s.ev.append(t.use(c)); return c
    def flag(s,c): s.ev.append((2048,2048*c))
    def unit(s,i,ctx,r,pal):
        m=s.m.setdefault((i,ctx),PM()); s.types[m.type]+=1
        if m.type<4:
            v=r.choice(pal)
            if len(pal)==256 and r.random()<.98: v=r.choice([x for x in pal if x not in m.sy] or pal) # many different values: the static types 2 and 3
            s.ev.append(v); m.raw(v); return v
        code=r.randrange(4096)
        if m.type==7: v=m.t.find(code); s.ev.append(m.t.use(v)); return v
        if m.type==6:
            while 1: # codes past the last symbol are errors
                h=[(p,k) for k,p in m.F if p<=code]; p,k=max(h) if h else (0,0)
                e=m.sy[m.F.index((k,p))] if h else 0
                if (e if h and p+k>code else (code-p-k>>m.fs)+e+1 if h else code>>m.fs)<256: break
                code=r.randrange(4096)
            v,a,b=m.ad6(code)
        else:
            if m.type==4: m.tot=256-len(m.f)+sum(m.f)
            while 1:
                keep=(m.sy[:],m.f[:],m.maxpos,m.tot); ok,v,a,b=m.ad45(code,4 if m.type==4 else 16)
                if v<256: break
                m.sy,m.f,m.maxpos,m.tot=keep; code=r.randrange(4096)
            if not ok: m.to5(v) if m.type==4 else m.to6b(v)
        s.ev.append((a,b)); return v
    def end(s):
        x=1<<23; o=bytearray()
        for e in reversed(s.ev):
            if isinstance(e,int): o.append(e); continue
            f,c=e
            while x>=f<<19: o.append(x&255); x>>=8
            x=(x//f<<12)+x%f+c
        return x.to_bytes(4,'little')+bytes(reversed(o))
def scpr(ver,w,h,bits,nf,seed,npal=6,rl=0,one=0):
    r=random.Random(seed); K=(V3 if ver==3 else V12)(ver); n=w*h; pal=[r.randrange(32 if bits==16 else 256) for _ in range(npal)]; out=[]; pic=None
    sh=0 if bits==16 and ver<3 else 2
    def ctxclr(c): return ((c&0x3fffff)>>16,(c&0x3f00)>>2) if bits==16 else ((c&0xffffff)>>18,(c&0xfc00)>>4)
    def units(cx,cx1):
        c=0
        for i in range(3):
            v=K.unit(i,cx+cx1,r,(range(256) if i==0 else [40*i]) if one else pal); cx1=cx<<6&0xfc0; cx=v>>sh; c|=v<<8*i
        return c,cx,cx1
    def run(p,lim):
        if rl: return K.val(('run',p),256,400,min(r.randrange(1,rl),lim))
        k=min(r.choice([1,2,3,r.randrange(1,40),r.randrange(1,256)]),lim); return K.val(('run',p),256,400,k)
    def grad(a,b,c): return sum(((a>>s&255)+(b>>s&255)-(c>>s&255)&255)<<s for s in (0,8,16))
    for fr in range(nf):
        if fr%7==0 or not pic:
            K.reset(); K.start(); pic=[]; cx=cx1=0; clr=0
            while len(pic)<w+1:
                clr,cx,cx1=units(cx,cx1); pic+=[clr]*run(0,n-len(pic))
            pt=0
            while len(pic)<n:
                p=r.choice([0,0,1,2,3,4,5]); K.val(('op',pt),6,1000,p); pt=p
                if p==0: clr,cx,cx1=units(cx,cx1)
                k=run(p,n-len(pic)); c=clr
                if p!=3:
                    for _ in range(k):
                        i=len(pic); c=clr if p==0 else pic[-1] if p==1 else pic[i-w] if p==2 else grad(pic[-1],pic[i-w],pic[i-w-1]) if p==4 else pic[i-w-1]
                        pic.append(c)
                cx,cx1=ctxclr(c)
            out.append((B(2,0) if ver==1 else B(18,0) if ver==2 else B(34))+K.end()); continue
        K.start(); prev=pic[:]; nx,ny=(w+15)//16,(h+15)//16; nb=nx*ny; bl=[0]*nb; a=r.randrange(nb//2); z=r.randrange(a,nb)
        for v in (a&255,a>>8,z&255,z>>8): K.val('range',256,1,v)
        while a<=z:
            f=K.val('fill',5,10,r.randrange(5)); c=K.val('count',256,20,r.randrange(1,5))
            for _ in range(c):
                if a<nb: bl[a]=f; a+=1
        cx=cx1=0
        for j in range(nb):
            f=bl[j]; X,Y=j%nx*16,j//nx*16; x1=y1=0; x2=y2=16
            if not f: continue
            if f-1&1:
                x1=r.randrange(min(16,w-X)); y1=r.randrange(16); x2=r.randrange(x1,16); y2=r.randrange(16)
                for i,v in enumerate((x1,y1,x2,y2)): K.val(('sxy',i),16,100,v)
                x2+=1; y2+=1
            if f-1&2:
                while 1:
                    mx,my=r.randrange(-40,40),r.randrange(-40,40)
                    if 0<=Y+my+y1<h and 0<=X+mx+x1<w: break
                if ver==3: K.flag(0)
                K.val('mvx',512,100,mx+256); K.val('mvy',512,100,my+256)
                for i in range(y1,y2):
                    if Y+i>=h or Y+i+my>=h: break
                    for q in range(x1,x2):
                        if X+q>=w or X+q+mx>=w: break
                        pic[(Y+i)*w+X+q]=prev[(Y+i+my)*w+X+q+mx]
                continue
            cells=[(yy,xx) for yy in range(Y+y1,min(Y+y2,h)) for xx in range(X+x1,min(X+x2,w))]; i=0; pt=0; clr=0
            while i<len(cells):
                p=r.randrange(6)
                if i==0: p=0
                if p in (2,4,5) and cells[i][0]<2 or p==1 and cells[i][0]<1 : p=0
                K.val(('op',pt),6,1000,p); pt=p
                if p==0: clr,cx,cx1=units(cx,cx1)
                k=run(p,len(cells)-i); c=clr
                for yy,xx in cells[i:i+k]:
                    o=yy*w+xx
                    c=clr if p==0 else pic[o-1] if p==1 else pic[o-w] if p==2 else prev[o] if p==3 else grad(pic[o-w],pic[o-1],pic[o-w-1]) if p==4 else pic[o-w-1]
                    pic[o]=c
                i+=k; cx,cx1=ctxclr(c)
        out.append((B(1,0) if ver<3 else B(1))+K.end())
    return out,K

def out(name,data,args='',frames=1):
    open(os.path.join(OUT,name),'wb').write(data); print(name,args,frames,sep='\t')
M='-max_error_rate 1 '
def vid(name,tag,w,h,f,k,frames=0,bits=24,extra=b'',keys=None,args=None):
    """An AVI file of k frames; a tag of more than four letters or in lower case is the name of the decoder."""
    fcc=len(tag)==4 and tag!='cpia'
    out(name,avi(tag if fcc else 'XXXX',w,h,bits,[f(i) for i in range(k)],extra,keys),args if args is not None else M+('' if fcc else '-c:v '+tag),frames or k)
IMG='-c:v %s -f image2'
def screenpressor():
    for ver in (1,2,3):
        for bits in (24,32,16):
            for npal in (3,40): out(f'scpr{ver}-{bits}-{npal}.avi',avi('SCPR',70,52,bits,scpr(ver,70,52,bits,14,ver*100+bits+npal,npal)[0]),M,14)
        for npal,one in ((3,0),(12,0),(3,1),(5,1)): out(f'scpr{ver}-short-{npal}-{one}.avi',avi('SCPR',96,80,24,scpr(ver,96,80,24,8,npal,npal,3,one)[0]),M,8)
def hnm_a(j,i): # version 0x4a: literals, skipped lines and copies in both directions
    k=j%6
    return B([0,0x40,0x80,1+j%30|0x40,1+j%20|0xc0,1+j%9][k])+(B(j) if k==0 else B(j,i) if k==1 else b'' if k==2 else L16(-j-40) if k==4 else L16(j*3))
def game():
    for v in (0x4a,0x40):
        f=(lambda i:b''.join(hnm_a(j,i) for j in range(100))+B(0xc0)) if v==0x4a else (lambda i:b''.join(B(0x21+j%7)+L16(0x8000+j*2) if j%3 else B(0,j,i) for j in range(100))+B(0x80))
        vid(f'hnm4-{v}.avi','hnm4video',64,48,lambda i:L32(0)+(B(0x49,0x5a,0,0)+noise(6000,i) if i%8==0 else B(0x49,0x55,0,0)+f(i)),40,bits=8,extra=B(v)+bytes(15))
    vid('sga-c1.avi','sga',64,48,lambda i:B(0xC1)+noise(7,i)+B([0,1,2,3,8,0x0a,0x88,0x80][i%8],1+i%4,8,6)+B16(48)+noise(6000,i),32,20,bits=8)
    vid('gdv.avi','gdv',64,48,lambda i:L32([1,2,5,6,8,0x18,0x38,0x32][i%8]|(i*3<<8))+noise(6000,i),32,20,bits=8)
    vid('imx.avi','simbiosis_imx',320,160,lambda i:noise(3000,i),32,20,bits=8)
    vid('cdtoons.avi','cdtoons',64,48,toons,20,bits=8)
    vid('mobiclip.avi','mobiclip',16,16,lambda i:L16((0xC000|i%2<<13|(12+i%50)<<7 if i%3==0 else 0x4000)|i)+noise(600,i),200,40)
def desktop():
    vid('cpia.avi','cpia',64,48,cpia,7)
    vid('xl.avi','xl',64,48,lambda i:noise(64*48,i),3)
    vid('clearvideo.avi','clearvideo',16,16,lambda i:B(2 if i%3==0 else 0)+noise(600,i),40,30)
    vid('msa1.avi','MSA1',16,16,lambda i:B32(0)+bytes(6)+B16(0,0,16,16)+bytes(4)+B(1+i*7%100)+bytes(4)+noise(3000,i),400,200)
    vid('msa1-p.avi','MSA1',32,32,lambda i:B32(i%3!=0)+bytes(6)+B16(0,0,32,32)+bytes(4)+B(1+i*7%100)+bytes(4)+noise(300,i),400,20)
    vid('prosumer.avi','BT20',16,8,lambda i:noise(28,i)+L32(8000)+noise(300,i),300,10)
    vid('mvdv.avi','MVDV',64,48,mvdv,12); vid('mvdv-lz.avi','MVDV',64,48,lz,12)
def agmvideo():
    for t in ('AGM1','AGM2','AGM3','AGM4','AGM5','AGM7'): vid(f'{t}.avi',t,64,48,lambda i:agm(t,i),12,12 if t in ('AGM4','AGM5') else 4,keys=lambda i:i%3==0)
def raw():
    for t in ('aprn','aprh'): vid(f'{t}.avi',t,104,40,praw,20,args=M+'-c:v prores_raw')
    for v in range(4): out(f'{v}.rw2',rw2(v),IMG%'rw2')
    for m in (45,76,77,78,79,88,89,90,91): out(f'{m}.cri',cri(m,64,48,m),IMG%'cri')
    out('jpeg.cri',cri(90,64,48,1,[ljpeg(32,24,k) for k in range(4)]),IMG%'cri')
def image():
    for n,(s,d) in enumerate((('+',8),('-',8),('+',12),('-',16),('',5))):
        out(f'{n}.pgx',b'PG ML '+s.encode()+f' {d} 37 21\n'.encode()+(noise(37*21,1) if d>8 else b'')+bytes(x>>(8-d) if d<8 else x for x in noise(37*21,2)))
    for c,n in ((1,20),(2,300),(3,400)): out(f'{c}.xpm',xpm(c,n))
    out('base.pcd',pcd(2)); out('4base.pcd',pcd(3),'-lowres 1'); out('16base.pcd',pcd(4)); out('overview.pcd',b'PCD_OPA'+bytes(3)+L16(3)+noise(60000,1),IMG%'photocd')
def imm5():
    def packets(f):
        d=open(os.path.join(sys.argv[3],f),'rb').read(); p=d.index(b'movi')+4; o=[]
        while d[p:p+4]==b'00dc': n=struct.unpack('<I',d[p+4:p+8])[0]; o+=[d[p+8:p+8+n]] if n else []; p+=8+n+(n&1) # empty chunks are skipped frames
        return o
    hd=lambda c,n,ix: B(0,c,0,0)+L32(n)+B(0,0,ix,0)+bytes(12)
    a=packets('a.avi'); b=packets('b.avi')
    out('imm5-h264.avi',avi('IMM5',176,144,24,[hd(1,len(x),0)+x for x in a]),'',30); out('imm5-hevc.avi',avi('IMM5',176,144,24,[hd(10,len(x),0)+x for x in b]),'',30)
    # the parameter sets of the format in front of slices that were not made for them: the pictures are concealed
    sl=[x[min([p for p in (x.find(b'\0\0\0\1\x65'),x.find(b'\0\0\0\1\x41')) if p>=0] or [0]):] for x in a]
    for ix in (1,2,3,7,17): out(f'imm5-sps{ix}.avi',avi('IMM5',176,144,24,[hd(1,len(x),ix)+x for x in sl]),M,1)
def blocks(hdr,n,ch,cnt): return b''.join(b''.join(hdr(i*ch+c) for c in range(ch))+noise(n,i) for i in range(cnt))
def audio():
    def a(c,ch,al,data,bits=4,ex=b'',frames=1): out(f'{c}-{ch}.wav',wav(ch,22050,al,bits,data,ex),'-c:a '+c,frames)
    sx=lambda i:L16(i*777&0xffff,i%89); xs=lambda i:L16(i%89,i*777&0xffff)
    for ch in (1,2):
        for c in ('adpcm_agm','adpcm_circus','adpcm_ima_escape','adpcm_ima_hvqm2','adpcm_ima_hvqm4','cbd2_dpcm','gremlin_dpcm'): a(c,ch,64*ch,noise(25600*ch,ch),4 if c[0]=='a' else 8,b'\1\0' if c=='adpcm_agm' else b'')
        a('fastaudio',ch,40*ch,noise(16000*ch,ch),8)
        a('adpcm_ima_acorn',ch,512+4*ch,blocks(sx,512,ch,40)); a('adpcm_ima_pda',ch,512+4*ch,blocks(sx,512,ch,40),frames=40)
        if ch==2: a('adpcm_ima_magix',ch,512+4*ch,blocks(sx,512,ch,40),frames=40)
        a('adpcm_ima_moflex',ch,516*ch,blocks(xs,512*ch,ch,40))
        a('adpcm_psxc',ch,65*ch,bytes(x%80 for x in noise(6500*ch,ch))); a('adpcm_zork',ch,64*ch,noise(6400,ch),8)
        a('misc4',ch,30,b''.join(noise(29,i)+b'\x55' for i in range(300)),frames=300)
        out(f'acm-{ch}.wav',acm(ch,ch,60),'-c:a interplayacm',60)
    out('acm-5.wav',acm(9,1,30,5,8),'-c:a interplayacm',30)
    a('adpcm_n64',1,72,noise(7200,1),4,B16(1,2,8)+b''.join(struct.pack('>h',random.Random(k).randrange(-900,900)) for k in range(128)))
globals()[GROUP]()
