# usage: python3 -I xref.py <exe> <target rva hex>...  - find 8-byte absolute pointers and rip-relative refs (lea/mov) to targets
import sys, pefile, struct, re
pe = pefile.PE(sys.argv[1], fast_load=True); IB = 0x140000000
img = pe.get_memory_mapped_image()
targets = [int(x, 16) for x in sys.argv[2:]]
for t in targets:
    pat = struct.pack('<Q', IB + t)
    for m in re.finditer(re.escape(pat), img):
        print(f"ptr {t:x} at {m.start():x}")
text = pe.sections[0]; tb = text.VirtualAddress; te = tb + text.Misc_VirtualSize
code = img[tb:te]
import numpy as np
arr = np.frombuffer(code, dtype=np.uint8)
# rip-relative disp32 at offset i means target = tb+i+4+disp (+ any imm after, assume 0)
d = np.frombuffer(code[:len(code)//4*4], dtype=np.int32)
for off in range(4):
    dd = np.frombuffer(code[off:off+((len(code)-off)//4)*4], dtype='<i4').astype(np.int64)
    pos = tb + off + np.arange(len(dd))*4
    for t in targets:
        hits = np.nonzero(pos + 4 + dd == t)[0]
        for h in hits: print(f"rip {t:x} disp@{pos[h]:x}")
