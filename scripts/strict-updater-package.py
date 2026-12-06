"""Pinned vpk preparation and byte-level full/portable/Setup/delta verification. No installer execution."""
import argparse, hashlib, io, json, pathlib, re, struct, subprocess, uuid, zipfile
REPO = pathlib.Path(__file__).resolve().parents[1]
IDENTITY = (REPO / 'src/Launcher.Infrastructure/Updates/StrictUpdaterIdentity.cs').read_text(encoding='utf-8')
EXPECTED = re.search(r'Sha256 = "([A-F0-9]{64})"', IDENTITY).group(1)
LENGTH = int(re.search(r'Length = (\d+)', IDENTITY).group(1))
VPK_SHA = 'AC9BE73846D9A7A76483F8684ABD1503CD50703B992727429DCDC045589C5E08'
SIGNATURE = bytes.fromhex('94f0b17b6893e02937eb34ef53aae7d42b54f5707ef5d6f57854983e5e94ed7d')

def digest(b): return hashlib.sha256(b).hexdigest().upper()
def updater(b):
    if len(b) != LENGTH or digest(b) != EXPECTED: raise ValueError('Untrusted updater binary')
def package(data, portable=False):
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        names=z.namelist()
        normalized=[n.replace('\\','/').rstrip('/') for n in names]
        if len({n.lower() for n in normalized}) != len(normalized): raise ValueError('Duplicate package path')
        for n in normalized:
            if any(p in ('','.', '..') or ':' in p or p.endswith(('.', ' ')) for p in n.split('/')) or n.lower().endswith('.__symlink'):
                raise ValueError('Unsafe package path: '+n)
            if (n.lower().endswith('.exe') and 'diagnostic' in pathlib.PurePosixPath(n).name.lower()) or n.lower().endswith(('.pfx','.p12')):
                raise ValueError('Diagnostic executable/test private certificate in artifact')
        target='Update.exe' if portable else 'lib/app/Squirrel.exe'
        candidates=[n for n in names if n.lower().endswith(('update.exe','squirrel.exe'))]
        if candidates != [target]: raise ValueError('Missing/ambiguous updater: '+repr(candidates))
        updater(z.read(target))
        manifests=[n for n in names if n.lower().endswith('.nuspec')]
        return z.read(manifests[0]) if len(manifests)==1 else None

def prepare(a):
    binary=a.updater.read_bytes(); updater(binary)
    tool_bytes=a.vpk.read_bytes()
    if digest(tool_bytes) != VPK_SHA: raise ValueError('vpk package provenance mismatch')
    if a.stage.exists(): raise ValueError('New, empty tool staging path required')
    a.stage.mkdir(parents=True)
    with zipfile.ZipFile(io.BytesIO(tool_bytes)) as z:
        for n in z.namelist():
            p=pathlib.PurePosixPath(n)
            if p.is_absolute() or '..' in p.parts or ':' in n: raise ValueError('Unsafe tool package')
        z.extractall(a.stage)
    target=a.stage/'vendor/update_x64.exe'
    target.write_bytes(binary)
    tool=a.stage/'tools/net10.0/any/vpk.dll'
    if not tool.is_file(): raise ValueError('Missing private vpk entry point')
    print(json.dumps(dict(Tool=str(tool),UpdaterSha256=EXPECTED,VpkSha256=VPK_SHA)))

def verify(a):
    binary=a.updater.read_bytes(); updater(binary)
    if a.stage.exists(): raise ValueError('New verification workspace required')
    a.stage.mkdir(parents=True)
    files=list(a.artifacts.iterdir()); rows=[]
    full=sorted(p for p in files if p.name.endswith('-full.nupkg'))
    portable=[p for p in files if p.name.endswith('-Portable.zip')]
    setup=[p for p in files if p.name.endswith('-Setup.exe')]
    if not full or len(portable)!=1 or len(setup)!=1: raise ValueError('Required artifacts missing/ambiguous')
    for p in full+portable:
        package(p.read_bytes(),p in portable)
        rows.append(dict(Path=str(p),SHA256=digest(p.read_bytes()),UpdaterSha256=EXPECTED))
    data=setup[0].read_bytes(); i=data.find(SIGNATURE)
    if i<16: raise ValueError('Setup bundle marker missing')
    offset,length=struct.unpack_from('<qq',data,i-16)
    if offset<=i+len(SIGNATURE) or length<=0 or offset+length>len(data): raise ValueError('Invalid Setup bundle range')
    bundled=data[offset:offset+length]; package(bundled)
    if digest(bundled) not in {digest(p.read_bytes()) for p in full}: raise ValueError('Setup embeds a different full package')
    rows.append(dict(Path=str(setup[0]),SHA256=digest(data),BundleSHA256=digest(bundled),UpdaterSha256=EXPECTED))
    # Reconstruct every delta with the hash-pinned native binary in fresh synthetic paths.
    # Patch never launches payloads or registers an installation.
    import xml.etree.ElementTree as ET
    def identity(p):
        with zipfile.ZipFile(p) as z:
            ns=[n for n in z.namelist() if n.endswith('.nuspec')]
            root=ET.fromstring(z.read(ns[0]))
            def value(key): return next(e.text for e in root.iter() if e.tag.split('}')[-1]==key)
            return value('id'),value('version'),z.read(ns[0])
    def version(v):
        m=re.fullmatch(r'(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?',v)
        if not m: raise ValueError('Invalid SemVer')
        pre=(1,) if m[4] is None else (0,tuple((0,int(p)) if p.isdigit() else (1,p) for p in m[4].split('.')))
        return tuple(map(int,m.group(1,2,3)))+(pre,)
    for delta in sorted(p for p in files if p.name.endswith('-delta.nupkg')):
        id_,v,manifest=identity(delta)
        bases=[p for p in full if identity(p)[0]==id_ and version(identity(p)[1])<version(v)]
        if not bases: raise ValueError('No verified full base for delta: '+str(delta))
        base=max(bases,key=lambda p:version(identity(p)[1])); _,_,old_manifest=identity(base)
        fixture=a.stage/uuid.uuid4().hex; current=fixture/'App/current'; current.mkdir(parents=True)
        app=current.parent; cache=fixture/'cache'; cache.mkdir()
        (app/'Update.exe').write_bytes(binary); (app/'.portable').write_bytes(b'')
        (current/'sq.version').write_bytes(old_manifest)
        output=fixture/'rebuilt-full.nupkg'; log=fixture/'patch.log'
        args=[str(app/'Update.exe'),'--silent','--log',str(log),'--rootDir',str(app),'--packageDir',str(cache),'patch','--old',str(base),'--delta',str(delta),'--output',str(output)]
        p=subprocess.Popen(args,stdout=subprocess.PIPE,stderr=subprocess.PIPE)
        try: out,err=p.communicate(timeout=120)
        except subprocess.TimeoutExpired: raise RuntimeError('Native patch timeout; process left untouched: '+str(p.pid))
        (fixture/'stdout.log').write_bytes(out); (fixture/'stderr.log').write_bytes(err)
        if p.returncode: raise ValueError('Delta reconstruction failed: '+str(log))
        package(output.read_bytes())
        targets=[p for p in full if identity(p)[:2]==(id_,v)]
        if len(targets)!=1: raise ValueError('Missing target full')
        with zipfile.ZipFile(output) as x,zipfile.ZipFile(targets[0]) as y:
            if set(x.namelist()) != set(y.namelist()) or any(x.read(n)!=y.read(n) for n in x.namelist()): raise ValueError('Delta reconstructed different content')
        rows.append(dict(Path=str(delta),SHA256=digest(delta.read_bytes()),Reconstructed=str(output),ReconstructedSHA256=digest(output.read_bytes()),UpdaterSha256=EXPECTED))
    result=dict(Status='PASS',UpdaterSha256=EXPECTED,Artifacts=rows)
    (a.stage/'verification.json').write_text(json.dumps(result,indent=2),encoding='utf-8')
    print(json.dumps(result))

if __name__=='__main__':
    p=argparse.ArgumentParser(); p.add_argument('mode',choices=['prepare','verify']);p.add_argument('--updater',type=pathlib.Path,required=True);p.add_argument('--stage',type=pathlib.Path,required=True);p.add_argument('--vpk',type=pathlib.Path);p.add_argument('--artifacts',type=pathlib.Path);a=p.parse_args()
    (prepare if a.mode=='prepare' else verify)(a)
