# usage: python3 -I calls.py <exe> <target rva hex>...  - find E8/E9 rel32 call/jmp sites and rip-relative refs to targets
import sys, pefile, numpy as np
pe = pefile.PE(sys.argv[1], fast_load=True)
img = pe.get_memory_mapped_image()
text = pe.sections[0]; tb = text.VirtualAddress; code = img[tb: tb + text.Misc_VirtualSize]
for t in [int(x, 16) for x in sys.argv[2:]]:
    for off in range(4):
        dd = np.frombuffer(code[off: off + ((len(code) - off) // 4) * 4], dtype='<i4').astype(np.int64)
        pos = tb + off + np.arange(len(dd)) * 4          # rva of disp32
        for h in np.nonzero(pos + 4 + dd == t)[0]:
            p = int(pos[h]); op = img[p - 1]
            kind = {0xe8: 'call', 0xe9: 'jmp'}.get(op, 'rip(%02x %02x)' % (img[p - 2], img[p - 1]))
            print(f"{t:x} <- {kind} at {p-1:x}")
