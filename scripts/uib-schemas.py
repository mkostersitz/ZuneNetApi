"""Dump the data schemas Zune's marketplace UI reads catalog XML with.

The Zune 4.8 PC software describes every catalog response it understands in compiled
UIX (UIB) resources inside ZuneMarketplaceResources.dll: data queries (the URL path,
for example ResourceType 'music/hub/podcast'), data types and data mappings (which
XPath fills which property). This reads them without running Zune.

    pip install pefile
    python scripts/uib-schemas.py "C:/Program Files/Zune/ZuneMarketplaceResources.dll" \
        MARKETPLACEDATA.SCHEMA.XML PODCASTDATA.SCHEMA.XML VIDEODATA.SCHEMA.XML

Format follows ZuneDev/MicrosoftIris UIX/Microsoft/Iris/Markup/CompiledMarkupLoader.cs.
Only DataType/DataQuery exports are handled (enough for the *.SCHEMA.XML resources).
"""
import struct,sys,re
import pefile
class R:
    def __init__(s,d,o=0): s.d=d; s.o=o
    def u16(s): v=struct.unpack_from('<H',s.d,s.o)[0]; s.o+=2; return v
    def u32(s): v=struct.unpack_from('<I',s.d,s.o)[0]; s.o+=4; return v
    def i32(s): v=struct.unpack_from('<i',s.d,s.o)[0]; s.o+=4; return v
    def b(s): v=s.d[s.o]; s.o+=1; return v
    def str(s):
        n=s.u16()
        if n==0xFFFF: return None
        if n&0x8000:
            n&=0x7fff; v=s.d[s.o:s.o+n].decode('latin1'); s.o+=n; return v
        v=s.d[s.o:s.o+2*n].decode('utf-16le'); s.o+=2*n; return v
def load(dll):
    pe=pefile.PE(dll); img=pe.get_memory_mapped_image(); res={}
    for t in pe.DIRECTORY_ENTRY_RESOURCE.entries:
      for n in t.directory.entries:
        name=str(n.name) if n.name else str(n.id)
        for l in n.directory.entries:
          s=l.data.struct; res[name]=img[s.OffsetToData:s.OffsetToData+s.Size]
    return res
res=load(sys.argv[1])
d=res['_DATATABLE.UIB']; r=R(d,8); [r.u32() for _ in range(4)]; assert r.str() is None
off=r.u32(); s=R(d,off); cnt=s.i32(); s.o+=(cnt+1)*4
S=[s.str() for _ in range(cnt)]
# deps
deps=[]
for _ in range(r.u16()): r.b(); deps.append(S[r.i32()])
ne=r.u16(); assert ne==0, ne
na=r.u16(); assert na==0
types=[]
for _ in range(r.u16()):
    dep=r.u16(); types.append(S[r.i32()])
ctors=r.u16()
for _ in range(ctors):
    r.u16(); n=r.u16(); r.o+=2*n
PROPS=[]
for _ in range(r.u16()):
    t=types[r.u16()]; PROPS.append((t,S[r.i32()]))
PT={}
print('deps',len(deps),'types',len(types))
def dump(name):
    d=res[name]; r=R(d,8); [r.u32() for _ in range(4)]; uri=r.str()
    exports=[]
    for _ in range(r.u16()): exports.append((S[r.i32()],r.i32()))
    for _ in range(r.u16()): r.i32(); r.u16(); r.i32()
    print('#####',name)
    for (ename,mt) in exports:
        depth=r.u16()
        base=types[r.u16()] if depth>1 else None
        r.u32();r.u32();r.u32()
        for _ in range(3):
            n=r.u32(); r.o+=4*n
        r.u32()
        for _ in range(r.u32()): r.i32(); r.b()
        ln=r.u32(); r.o+=ln
        r.i32()
        extra=''
        if mt==1:
            for _ in range(r.u16()): r.i32(); r.u32()
        else:
            r.b()
            if mt==3: raise Exception('effect')
            if mt==5:
                prov=S[r.i32()]; rt=types[r.u16()]; extra=' provider=%s result=%s'%(prov,rt)
        props=[]
        for _ in range(r.u16()):
            pn=S[r.i32()]; r.b()
            if r.b(): r.u16(); r.u16()
            pt=types[r.u16()]
            if mt==4:
                a=r.u16(); pt+=('<%s>'%types[a]) if a!=0xFFFF else ''
            if mt==5:
                if r.b(): pt+=' default='+repr(decode(r,pt))
                r.b(); a=r.u16(); pt+=('<%s>'%types[a]) if a!=0xFFFF else ''
            props.append('%s:%s'%(pn,pt)); PT[(ename,pn)]=pt.split(' ')[0]
        for _ in range(2):
            for _ in range(r.u16()):
                r.i32(); r.u16(); n=r.u32(); r.o+=2*n; n=r.u32(); r.o+=4*n; r.i32(); r.b(); r.u32()
        print('%s %s%s base=%s\n    %s'%(['?','UI','Class','Effect','DataType','DataQuery'][mt],ename,extra,base,', '.join(props)))
    # data mappings: skip member import tables (shared) ; next is datamappings
    for _ in range(r.u16()):
        tt=types[r.u16()]; prov=S[r.i32()]
        print('MAPPING %s provider=%s'%(tt,prov))
        for _ in range(r.u16()):
            src=S[r.i32()]; tgt=S[r.i32()]; pi=r.u16(); ot,pn=PROPS[pi]
            dv=''
            if r.b():
                t=PT.get((ot,pn)) or GT.get(pn,'String')
                dv=' default=%r'%(decode(r,t),)
            tgt=pn+(' ['+tgt+']' if tgt else '')
            print('    %-50s -> %s%s'%(src,tgt,dv))
GT={'Id':'String','Title':'String'}
def decode(r,t):
    if t=='Guid': v=r.d[r.o:r.o+16]; r.o+=16; return v.hex()
    if t=='DateTime': v=struct.unpack_from('<q',r.d,r.o)[0]; r.o+=8; return v
    if t in('Int64','Long'): r.o+=8; return 'i64'
    if t=='Double': r.o+=8; return 'dbl'
    if t in('String',): return r.str()
    if t in('Int32','Int','Single'): return r.i32()
    if t in('Boolean','Bool'): return r.b()
    raise Exception('decode '+t)
for n in ['MARKETPLACEDATA.SCHEMA.XML','PODCASTDATA.SCHEMA.XML','VIDEODATA.SCHEMA.XML','RECOMMENDATIONSDATA.SCHEMA.XML']:
    import io,contextlib
    with contextlib.redirect_stdout(io.StringIO()):
        try: dump(n)
        except Exception: pass
for n in sys.argv[2:]:
    try: dump(n)
    except Exception as e: print('ERR',n,e)
