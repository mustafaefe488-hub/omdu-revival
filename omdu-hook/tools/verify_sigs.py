# Verifies the signatures/anchors used by src/ue3.cpp against a SpitfireGame.exe and prints the resolved RVAs.
# usage: python3 -I verify_sigs.py <SpitfireGame.exe>
import sys, re, struct, pefile
pe = pefile.PE(sys.argv[1], fast_load=True); IB = pe.OPTIONAL_HEADER.ImageBase
img = pe.get_memory_mapped_image()
sec = {s.Name.rstrip(b'\0').decode(): s for s in pe.sections}
T = sec['.text']; tb, te = T.VirtualAddress, T.VirtualAddress + T.Misc_VirtualSize
R = sec['.rdata']; D = sec['.data']
def pat(p):
    out = b''
    for t in p.split():
        out += b'.' if t == '??' else re.escape(bytes([int(t, 16)]))
    return re.compile(out, re.S)
def find(p): return [m.start() for m in pat(p).finditer(img, tb, te)]
def d32(a): return struct.unpack_from('<i', img, a)[0]
def rip(a, off, ln): return a + ln + d32(a + off)
def wstr(s):
    b = (s + '\0').encode('utf-16le'); r = []
    for m in re.finditer(re.escape(b), img[R.VirtualAddress:R.VirtualAddress + R.Misc_VirtualSize]):
        a = R.VirtualAddress + m.start()
        if a % 2 == 0 and img[a-2:a] == b'\0\0': r.append(a)
    return r
def refs(t):
    r = []
    for a in range(tb, te - 4):
        pass
    return r
import numpy as np
code = np.frombuffer(img[tb:te], dtype=np.uint8)
def riprefs(t):
    out = []
    for off in range(4):
        n = (len(code) - off) // 4
        dd = np.frombuffer(img[tb + off: tb + off + n * 4], dtype='<i4').astype(np.int64)
        pos = tb + off + np.arange(n) * 4
        out += [int(x) for x in pos[np.nonzero(pos + 4 + dd == t)[0]]]
    return sorted(out)
res = {}
def one(name, p):
    h = find(p); print(f"{name}: {len(h)} match(es) {[hex(x) for x in h[:4]]}"); return h[0] if len(h) == 1 else None
a = one('GetWorldInfo/NetMode', '33 D2 48 8B C8 E8 ?? ?? ?? ?? C6 80 ?? ?? 00 00 03')
if a: res['GetWorldInfo'] = rip(a + 5, 1, 5); res['NetModeOffset'] = d32(a + 12)
a = one('Listen/GWorld', '4C 8D 44 24 ?? 48 8B D0 48 8B 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 85 C0 0F 85 ?? ?? ?? ?? 45 33 C9 4C 8D 05')
if a: res['GWorld'] = rip(a + 8, 3, 7); res['UWorld::Listen'] = rip(a + 15, 1, 5)
a = one('NetObjectNotifies/AddItem', '48 8D 54 24 ?? 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 49 8B 8C 24 ?? ?? 00 00 48 8B 05')
if a: res['NetObjectNotifies'] = rip(a + 5, 3, 7); res['AddItem'] = rip(a + 12, 1, 5)
a = one('ProcessEvent', '4D 8B E8 48 8B FA 4C 8B E1 F7 82 ?? ?? 00 00 02 04 00 00')
if a:
    for e in pe.__class__.__dict__ and []: pass
    res['ProcessEvent (inside)'] = a
a = one('ProcessInternal', '48 8B 52 14 8B B2 ?? ?? 00 00 83 E6 20 48 8B 01')
if a: res['ProcessInternal (inside)'] = a
for s, name, back, chk in ((r'USEALLAVAILABLECORES', 'GEngine', 18, b'\x48\x89\x05'), (r'SEEKFREEPACKAGEMAP', 'GUseSeekFreePackageMap', 12, b'\x83\x3d')):
    for w in wstr(s):
        for r in riprefs(w):
            lea = r - 3; m = lea - back
            if img[m:m + len(chk)] == chk:
                res[name] = rip(m, 3, 7) if name == 'GEngine' else m + 7 + d32(m + 2)
                print(f"{name}: anchor {s} ref at {lea:x}")
for w in wstr("Hardcoded name '%s' at index %i was duplicated. Existing entry is '%s'."):
    for r in riprefs(w):
        for i in range(r, r + 0x100):
            if img[i:i+3] == b'\x4c\x8b\x0d': res['GNames'] = rip(i, 3, 7); break
# native table: "ASpitfireGameInfoexecIsPlayerGuidValid"
s = b'ASpitfireGameInfoexecIsPlayerGuidValid\0'
sa = img.find(s, R.VirtualAddress, R.VirtualAddress + R.Misc_VirtualSize)
p = img.find(struct.pack('<Q', IB + sa), D.VirtualAddress, D.VirtualAddress + D.SizeOfRawData)
if sa > 0 and p > 0:
    ex = struct.unpack_from('<Q', img, p + 8)[0] - IB
    res['execIsPlayerGuidValid'] = ex
    for i in range(ex, ex + 0x100):
        if img[i:i+4] == b'\x48\x8b\xce\xe8': res['IsPlayerGuidValid'] = rip(i + 3, 1, 5); break
# waves.cpp: GRI natives with a Standalone-only local ReplicatedEvent (cmp byte [rax+NetMode],0; jne -> patched to 1; je)
for nm, sg, cmp in [('SetGameEndingWave', '40 57 48 83 EC 20 48 8B 81 40 01 00 00 89 91 BC 08 00 00 48 8B F9 80 B8 ?? ?? ?? ?? 00 75', 22),
                    ('SetKeystoneMode', '40 57 48 83 EC 20 81 A1 20 07 00 00 FF 7F FF FF 48 8B 81 40 01 00 00 83 E2 01 C1 E2 0F 48 8B F9 09 91 20 07 00 00 80 B8 ?? ?? ?? ?? 00 75', 38)]:
    a = one(nm, sg)
    if a:
        res['URGameReplicationInfo::' + nm] = a
        ok = d32(a + cmp + 2) == res.get('NetModeOffset') and b'\xff\x93\xa0\x02\x00\x00' in img[a + cmp + 9:a + cmp + 9 + img[a + cmp + 8]]
        print(f"  {nm}: NetMode offset {d32(a + cmp + 2):#x}, RunReplicatedEvent in skipped block: {ok}")
# waves.cpp: URGameReplicationInfo::GiveSurvivalWaveNotification (detoured on the listen host; GRI vtable +0xA48)
a = one('GiveSurvivalWaveNotification', '48 83 EC 28 F7 81 20 07 00 00 00 40 00 00 0F 84 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 89 6C 24 38 48 89 7C 24 48 33 ED 4C 89 64 24 20 4C 63 A0 F0 06 00 00')
if a:
    res['URGameReplicationInfo::GiveSurvivalWaveNotification'] = a
    vslot = [hex(r - 0xA48) for r in range(R.VirtualAddress, R.VirtualAddress + R.Misc_VirtualSize - 8, 8)
             if struct.unpack_from('<Q', img, r)[0] == IB + a]
    print(f"  GiveSurvivalWaveNotification: vtable refs (vtable base if slot 0xa48) {vslot[:4]}")
def fstart(rva):
    pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY['IMAGE_DIRECTORY_ENTRY_EXCEPTION']])
    for e in pe.DIRECTORY_ENTRY_EXCEPTION:
        if e.struct.BeginAddress <= rva < e.struct.EndAddress: return e.struct.BeginAddress
for k in list(res):
    if k.endswith('(inside)'): res[k.replace(' (inside)', '')] = fstart(res.pop(k))
for k, v in res.items(): print(f"  {k:24s} {v:#x}")
