# usage: python3 -I dis.py <exe> <rva hex> [count]   - disassemble with string annotations
import sys, pefile, capstone, re
pe = pefile.PE(sys.argv[1], fast_load=True)
IB = 0x140000000
rva = int(sys.argv[2], 16); n = int(sys.argv[3]) if len(sys.argv) > 3 else 30
data = pe.get_data(rva, n * 15)
md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
def s_at(r):
    try: b = pe.get_data(r, 160)
    except Exception: return None
    if len(b) > 4 and b[1] == 0 and 32 <= b[0] < 127:
        w = b.decode('utf-16le', 'replace').split('\0')[0]
        if len(w) >= 3 and all(32 <= ord(c) < 127 for c in w): return 'L"' + w + '"'
    a = b.split(b'\0')[0]
    if len(a) >= 4 and all(32 <= c < 127 for c in a): return '"' + a.decode() + '"'
    return None
for i, ins in enumerate(md.disasm(data, IB + rva)):
    if i >= n: break
    note = ''
    m = re.search(r'\[rip ([+-]) 0x([0-9a-f]+)\]', ins.op_str)
    if m:
        t = ins.address + ins.size + (int(m.group(2), 16) * (1 if m.group(1) == '+' else -1)) - IB
        note = f'  ; ->{t:x} ' + (s_at(t) or '')
    print(f"{ins.address - IB:08x}  {ins.bytes.hex():<24} {ins.mnemonic} {ins.op_str}{note}")
