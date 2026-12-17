# usage: python3 -I natives.py <exe> [substring...]  - dump UE3 native tables {char* "AClassexecFunc", fnptr} -> RVAs
import sys, pefile, struct, re
pe = pefile.PE(sys.argv[1], fast_load=True); IB = 0x140000000
img = pe.get_memory_mapped_image()
rd = next(s for s in pe.sections if s.Name.startswith(b'.rdata')); da = next(s for s in pe.sections if s.Name.startswith(b'.data'))
out = {}
for sec in (rd, da):
    b = img[sec.VirtualAddress: sec.VirtualAddress + sec.Misc_VirtualSize]
    for off in range(0, len(b) - 16, 8):
        p, f = struct.unpack_from('<QQ', b, off)
        if IB + 0x1810000 <= p < IB + 0x2440000 and IB + 0x1000 <= f < IB + 0x1810000:
            s = img[p - IB: p - IB + 120].split(b'\0')[0]
            if b'exec' in s and s[:1] in (b'A', b'U'):
                try: out[s.decode()] = f - IB
                except: pass
subs = sys.argv[2:]
for k, v in sorted(out.items()):
    if not subs or any(x.lower() in k.lower() for x in subs): print(f"{v:08x} {k}")
print(len(out), "natives", file=sys.stderr)
