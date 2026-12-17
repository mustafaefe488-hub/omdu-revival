#!/usr/bin/env python3
"""Tests for omdu_tex.py. Usage: python -I run_tests.py <tools dir> <samples gamedir> <work dir> [contact.png]

Never modifies the samples; works on copies in <work dir>."""
import hashlib
import json
import os
import shutil
import struct
import sys
import time

TOOLS, SAMPLES, WORK = sys.argv[1], sys.argv[2], sys.argv[3]
CONTACT = sys.argv[4] if len(sys.argv) > 4 else os.path.join(WORK, 'contact.png')
sys.path.insert(0, TOOLS)
import omdu_tex as T  # noqa: E402

COOKED = os.path.join('SpitfireGame', 'CookedPCConsole')
SMALL = ['PvE_Baths_Geo.upk', 'PvE_Baths.upk', 'pawn_guardianscurvy_SF.upk']
DUP = 'PvE_DupTest_Geo.upk'  # copy of PvE_Baths_Geo.upk: simulates seekfree duplicates in another map
FAILS = []


def check(cond, msg):
    print(('  PASS ' if cond else '  FAIL ') + msg, flush=True)
    if not cond:
        FAILS.append(msg)


def md5(p):
    return T.md5_file(p)


# ---------------------------------------------------------------------------------------------
# DXT helpers for synthesizing data (exact 2x nearest upscale by remapping block indices)
# ---------------------------------------------------------------------------------------------

def upscale2x_dxt(fmt, data, w, h):
    bs = 8 if fmt == 'PF_DXT1' else 16
    bw, bh = max(1, w // 4), max(1, h // 4)
    out = bytearray(bw * 2 * bh * 2 * bs)
    obw = bw * 2
    for by in range(bh):
        for bx in range(bw):
            blk = data[(by * bw + bx) * bs:(by * bw + bx + 1) * bs]
            if bs == 16:
                a0, a1 = blk[0], blk[1]
                abits = int.from_bytes(blk[2:8], 'little')
            col = blk[bs - 8:]
            ends, idx = col[:4], struct.unpack('<I', col[4:])[0]
            for qy in range(2):
                for qx in range(2):
                    ni = 0
                    na = 0
                    for y in range(4):
                        for x in range(4):
                            sk = (qy * 2 + y // 2) * 4 + (qx * 2 + x // 2)
                            k = y * 4 + x
                            ni |= ((idx >> (2 * sk)) & 3) << (2 * k)
                            if bs == 16:
                                na |= ((abits >> (3 * sk)) & 7) << (3 * k)
                    nb = (bytes([a0, a1]) + na.to_bytes(6, 'little') if bs == 16 else b'') + ends + struct.pack('<I', ni)
                    o = ((by * 2 + qy) * obw + bx * 2 + qx) * bs
                    out[o:o + bs] = nb
    return bytes(out)


def tile_dxt(fmt, data, w, h, W, H):
    """Tile a w x h DXT image into W x H (block-level tiling)."""
    bs = 8 if fmt == 'PF_DXT1' else 16
    bw, bh = max(1, w // 4), max(1, h // 4)
    rows = [data[r * bw * bs:(r + 1) * bw * bs] for r in range(bh)]
    out = bytearray()
    for y in range(max(1, H // 4)):
        r = rows[y % bh]
        n = max(1, W // 4)
        out += (r * (n // bw + 1))[:n * bs]
    return bytes(out)


def nearest2x_rgba(rgba, w, h):
    out = bytearray(w * h * 16)
    for y in range(h * 2):
        row = rgba[(y // 2) * w * 4:(y // 2 + 1) * w * 4]
        r2 = bytearray(w * 8)
        for x in range(w):
            px = row[x * 4:x * 4 + 4]
            r2[x * 8:x * 8 + 4] = px
            r2[x * 8 + 4:x * 8 + 8] = px
        out[y * w * 8:(y + 1) * w * 8] = r2
    return bytes(out)


def write_dds(path, fmt, w, h, mips, dx10=False):
    fourcc = {'PF_DXT1': b'DXT1', 'PF_DXT5': b'DXT5'}[fmt]
    hdr = bytearray(128)
    hdr[:4] = b'DDS '
    flags = 0x1 | 0x2 | 0x4 | 0x1000 | 0x20000 | 0x80000
    struct.pack_into('<7I', hdr, 4, 124, flags, h, w, len(mips[0]), 0, len(mips))
    struct.pack_into('<II4s', hdr, 76, 32, 0x4, b'DX10' if dx10 else fourcc)
    struct.pack_into('<I', hdr, 108, 0x1000 | 0x8 | 0x400000)
    ext = b''
    if dx10:
        ext = struct.pack('<5I', 72 if fmt == 'PF_DXT1' else 78, 3, 0, 1, 0)  # *_UNORM_SRGB
    with open(path, 'wb') as f:
        f.write(bytes(hdr) + ext + b''.join(mips))


# ---------------------------------------------------------------------------------------------
# setup: copy samples, synthesize Textures.tfc / CharTextures.tfc (sparse, tiled content)
# ---------------------------------------------------------------------------------------------

def setup():
    game = os.path.join(WORK, 'game')
    if os.path.isdir(WORK):
        shutil.rmtree(WORK)
    os.makedirs(os.path.join(game, COOKED))
    for fn in SMALL + ['pve_baths_Lighting.tfc']:
        shutil.copy2(os.path.join(SAMPLES, COOKED, fn), os.path.join(game, COOKED, fn))
    shutil.copy2(os.path.join(SAMPLES, COOKED, SMALL[0]), os.path.join(game, COOKED, DUP))
    shutil.copy2(os.path.join(SAMPLES, 'SpitfireGame', 'PCConsoleTOC.txt'), os.path.join(game, 'SpitfireGame', 'PCConsoleTOC.txt'))
    files = {}
    written = set()
    synth = 0
    for fn in SMALL:
        pkg = T.Package(os.path.join(game, COOKED, fn))
        for e, t in T.iter_textures(pkg, ('Texture2D',)):
            tfcname = t.tfc_name
            if not tfcname or tfcname.lower().endswith('_lighting'):
                continue
            inl = [m for m in t.mips if m.data is not None]
            if not inl or t.fmt not in ('PF_DXT1', 'PF_DXT5'):
                continue
            base = inl[0]
            for m in t.mips:
                if not (m.flags & T.BULK_SEPARATE_FILE) or m.flags & T.BULK_UNUSED or (tfcname, m.offset) in written:
                    continue
                raw = tile_dxt(t.fmt, base.data, base.w, base.h, m.w, m.h)
                assert len(raw) == m.count, (len(raw), m.count)
                chunk = T.make_compressed_chunk(raw)
                if len(chunk) > m.disk_size:  # does not fit the original slot: use a flat fill
                    bs = 8 if t.fmt == 'PF_DXT1' else 16
                    raw = base.data[:bs] * (m.count // bs)
                    chunk = T.make_compressed_chunk(raw)
                assert len(chunk) <= m.disk_size, (pkg.object_path(e), len(chunk), m.disk_size)
                f = files.get(tfcname)
                if f is None:
                    f = files[tfcname] = open(os.path.join(game, COOKED, tfcname + '.tfc'), 'wb')
                f.seek(m.offset)
                f.write(chunk)
                written.add((tfcname, m.offset))
                synth += 1
    for f in files.values():
        f.close()
    print('setup: %d synthetic TFC mips written into %s' % (synth, sorted(files)))
    return game


# ---------------------------------------------------------------------------------------------

def test_lzo():
    print('[0] LZO / DXT fallbacks')
    raw = open(os.path.join(SAMPLES, COOKED, 'pve_baths_Lighting.tfc'), 'rb').read()
    pkg = T.Package(os.path.join(SAMPLES, COOKED, 'PvE_Baths.upk'))
    n = ok = 0
    for e, t in T.iter_textures(pkg, ('LightMapTexture2D',)):
        for m in t.mips:
            if m.flags & T.BULK_SEPARATE_FILE:
                n += 1
                tag, blk, cs, us = struct.unpack_from('<IIii', raw, m.offset)
                nb = (us + blk - 1) // blk
                p = m.offset + 16 + 8 * nb
                good = True
                for i in range(nb):
                    c, u = struct.unpack_from('<ii', raw, m.offset + 16 + 8 * i)
                    blob = raw[p:p + c]
                    p += c
                    good &= T._lzo1x_decompress_py(blob, u) == T._lzo.decompress(blob, False, u)
                ok += good
    check(n > 0 and ok == n, 'pure-Python LZO1X decoder == python-lzo on %d real TFC chunks' % n)
    data = os.urandom(300000) + b'\x00' * 5000
    for sz in (0, 1, 3, 4, 238, 239, 255 + 18, 131072):
        s = T._lzo1x_store_py(data[:sz])
        if not (T._lzo.decompress(s, False, sz) == data[:sz] == T._lzo1x_decompress_py(s, sz)):
            check(False, 'literal-only LZO stream size %d' % sz)
    check(True, 'literal-only LZO streams decode with python-lzo and the pure decoder')
    # DXT numpy vs pure python
    tex = [t for e, t in T.iter_textures(pkg) if t.fmt in ('PF_DXT1', 'PF_DXT5')]
    same = 0
    for t in tex[:8]:
        m = [m for m in t.mips if m.data is not None][0]
        same += T._decode_dxt_np(t.fmt, m.data, m.w, m.h) == T._decode_dxt_py(t.fmt, m.data, m.w, m.h)
    check(same == min(8, len(tex)), 'numpy DXT decoder == pure-Python decoder (%d mips)' % same)


def test_roundtrip(game):
    print('[1] round-trip: decompress + save uncompressed without changes')
    for fn in SMALL + ['SpitfireGame.upk']:
        src = os.path.join(SAMPLES, COOKED, fn) if fn == 'SpitfireGame.upk' else os.path.join(game, COOKED, fn)
        t0 = time.time()
        a = T.Package(src)
        out = os.path.join(WORK, 'rt_' + fn)
        a.save_uncompressed(out)
        b = T.Package(out)
        good = (a.guid == b.guid and a.generations == b.generations and a.names == b.names and
                a.data[a.import_offset:a.export_offset] == b.data[b.import_offset:b.export_offset] and
                len(a.exports) == len(b.exports) and a.texture_allocations == b.texture_allocations and
                a.package_source == b.package_source and a.additional_packages == b.additional_packages)
        exp_same = all(a.export_data(x) == b.export_data(y) and x.entry == y.entry for x, y in zip(a.exports, b.exports))
        whole = open(out, 'rb').read() == a.build_summary(package_flags=a.package_flags & ~T.PKG_STORE_COMPRESSED, compression=0) + a.data[a.name_offset:]
        check(good and exp_same and whole and not b.chunks and b.compression == 0 and not (b.package_flags & T.PKG_STORE_COMPRESSED),
              '%s: %d names/%d imports/%d exports identical, GUID %s kept, file == summary+logical stream (%.1fs, %d MB)' % (
                  fn, len(b.names), len(b.imports), len(b.exports), a.guid.hex()[:8], time.time() - t0, os.path.getsize(out) >> 20))
        os.remove(out)
        if fn == 'SpitfireGame.upk':
            n = sum(1 for e in a.exports if e.size > 0 and a.class_name(e) in ('Texture2D', 'LightMapTexture2D', 'ShadowMapTexture2D'))
            parsed = list(T.iter_textures(a, ('Texture2D', 'LightMapTexture2D', 'ShadowMapTexture2D')))
            check(len(parsed) == n, 'SpitfireGame.upk: all %d texture exports parse (props, mips, tail)' % n)


def test_export(game):
    print('[3] export on samples')
    out = os.path.join(WORK, 'export')
    st = T.main(['export', game] + SMALL + ['--out', out, '--fresh', '--scan-duplicates'])
    man = json.load(open(os.path.join(out, 'manifest.json')))
    pngs = os.listdir(os.path.join(out, 'png'))
    check(st['png'] == len(pngs) == len(man['textures']) and len(pngs) > 100,
          'export wrote %d PNGs, %d manifest entries, %d duplicate instances' % (len(pngs), len(man['textures']), st['dup']))
    lods = set(t['lodgroup'] for t in man['textures'])
    check(not any(k in l.upper() for l in lods for k in ('_UI', 'LIGHTMAP', 'SHADOWMAP', 'EFFECTS')), 'no skipped LOD groups exported: %s' % sorted(lods))
    check(all(max(t['width'], t['height']) >= 128 for t in man['textures']), 'all exported >= 128px')
    dup = [t for t in man['textures'] if len(t['packages']) > 1]
    check(len(dup) > 150 and all(t['packages'] == [SMALL[0], DUP] for t in man['textures'] if t['package'] == SMALL[0]),
          '%d textures found in more than one package, e.g. %s -> %s' % (
        len(dup), dup[0]['object_path'] if dup else '-', dup[0]['packages'] if dup else '-'))
    nm = [t for t in man['textures'] if t['is_normal_map']]
    print('    normal maps: %d, with alpha: %d' % (len(nm), sum(t['has_alpha'] for t in man['textures'])))
    # verify PNG decode of one image against decoder
    return out, man


def read_png(path):
    import zlib
    b = open(path, 'rb').read()
    w, h = struct.unpack('>II', b[16:24])
    p, idat = 8, b''
    while p < len(b):
        n = struct.unpack('>I', b[p:p + 4])[0]
        t = b[p + 4:p + 8]
        if t == b'IDAT':
            idat += b[p + 8:p + 8 + n]
        p += 12 + n
    raw = zlib.decompress(idat)
    return w, h, b''.join(raw[y * (w * 4 + 1) + 1:(y + 1) * (w * 4 + 1)] for y in range(h))


def test_inject(game, man_dir, man):
    print('[2] inject synthetic 2x DDS for 3 textures of PvE_Baths_Geo.upk')
    cooked = os.path.join(game, COOKED)
    geo = os.path.join(cooked, 'PvE_Baths_Geo.upk')
    orig = T.Package(geo)
    want = ['CrapeMyrtle_RT.Texture.CrapeMyrtle_TextureAtlas_Diffuse',  # DXT5, 512x1024
            'OrderCastle_WoodenPlatform.Texture.WoodenFloorsB_nm',      # normal map
            'GroundTextures.Texture.Grass4_df']
    ents = {t['object_path']: t for t in man['textures']}
    dds_dir = os.path.join(WORK, 'dds')
    os.makedirs(dds_dir, exist_ok=True)
    expected = {}
    sub = {'tool': 'omdu_tex', 'version': 1, 'textures': []}
    for k, op in enumerate(want):
        ent = ents[op]
        sub['textures'].append(ent)
        e = [e for e in orig.exports if orig.object_path(e) == op][0]
        t = T.Texture(orig, e)
        top = t.top_mip_index()
        chain = [(m.w, m.h, t.mip_bytes(i, cooked)) for i, m in enumerate(t.mips) if i >= top]
        w, h, d0 = chain[0]
        up = upscale2x_dxt(t.fmt, d0, w, h)
        mips = [up] + [d for _, _, d in chain]
        write_dds(os.path.join(dds_dir, ent['dds_name']), t.fmt, 2 * w, 2 * h, mips, dx10=(k == 1))
        expected[op] = (t.fmt, 2 * w, 2 * h, mips, e.index, len(t.mips))
        print('    %s %s %dx%d -> %dx%d, %d mips (in %s)' % (op, t.fmt, w, h, 2 * w, 2 * h, len(mips), ent['packages']))
    mpath = os.path.join(WORK, 'manifest_sub.json')
    json.dump(sub, open(mpath, 'w'), indent=1)
    md5_before = {fn: md5(os.path.join(cooked, fn)) for fn in SMALL}
    toc = os.path.join(game, 'SpitfireGame', 'PCConsoleTOC.txt')
    toc_before = md5(toc)
    bdir = os.path.join(WORK, 'backup')
    rep = T.main(['inject', game, '--manifest', mpath, '--dds-dir', dds_dir, '--backup-dir', bdir])
    check(rep['textures'] == 3 and rep['instances'] == 6 and rep['packages'] == 2 and not rep['failed'], 'inject reported 3 textures, %d instances, %d packages, no failures' % (rep['instances'], rep['packages']))
    hd = os.path.join(cooked, 'OMDU_HD.tfc')
    check(os.path.isfile(hd), 'OMDU_HD.tfc created (%d bytes)' % os.path.getsize(hd))
    new = T.Package(geo)
    check(new.guid == orig.guid and new.generations == orig.generations, 'GUID and Generations unchanged')
    check(new.compression == 0 and not new.chunks and not (new.package_flags & T.PKG_STORE_COMPRESSED), 'saved uncompressed')
    check(new.names[:len(orig.names)] == orig.names and 'OMDU_HD' in new.names[len(orig.names):], 'name table = original + OMDU_HD')
    hdf = open(hd, 'rb').read()
    for op, (fmt, w, h, mips, idx, n_old) in expected.items():
        e = new.exports[idx]
        t = T.Texture(new, e)
        ok = (new.object_path(e) == op and t.prop('SizeX') == w and t.prop('SizeY') == h and t.prop('OriginalSizeX') == w and
              t.prop('OriginalSizeY') == h and len(t.mips) == len(mips) == n_old + 1 and t.tfc_name == 'OMDU_HD' and
              t.prop('MipTailBaseIdx') == len(mips) - 1)
        inl = [i for i, m in enumerate(t.mips) if m.data is not None]
        ok &= t.prop('FirstResourceMemMip') == inl[0] and all(max(t.mips[i].w, t.mips[i].h) <= 64 for i in inl) and len(inl) == 7
        data_ok = all(t.mip_bytes(i, cooked) == mips[i] for i in range(len(mips)))
        # mips read straight from OMDU_HD.tfc
        tfc_ok = all(T.read_compressed_chunk(hdf, m.offset, T.COMPRESS_LZO)[0] == mips[i] and m.flags == 0x11
                     for i, m in enumerate(t.mips) if m.flags & T.BULK_SEPARATE_FILE)
        check(ok and data_ok and tfc_ok, '%s: %dx%d, %d mips (%d in OMDU_HD.tfc, %d inline), data identical to DDS' % (
            op, w, h, len(t.mips), len(t.mips) - len(inl), len(inl)))
    # duplicate package: same textures patched, pointing at the same OMDU_HD.tfc offsets (written once)
    dup = T.Package(os.path.join(cooked, DUP))
    same = 0
    for op, (fmt, w, h, mips, idx, n_old) in expected.items():
        a = T.Texture(new, new.exports[idx])
        b = T.Texture(dup, dup.exports[idx])
        same += [(m.flags, m.offset, m.disk_size, m.w, m.h) for m in a.mips if m.flags & 1] == \
                [(m.flags, m.offset, m.disk_size, m.w, m.h) for m in b.mips if m.flags & 1] and b.tfc_name == 'OMDU_HD'
    nchunks = sum(sum(1 for i in range(len(x[3])) if max(x[1] >> i, x[2] >> i) > 64) for x in expected.values())
    check(same == 3 and rep['tfc'][0][1] == sum(len(T.make_compressed_chunk(x[3][i])) for x in expected.values()
                                                 for i in range(len(x[3])) if max(x[1] >> i, x[2] >> i) > 64),
          'duplicate package %s patched too; both reference the same %d TFC chunks (each written once)' % (DUP, nchunks))
    # every inline bulk payload in the new file points at its own absolute position
    bad = 0
    total = 0
    for e in new.exports:
        if e.size <= 0:
            continue
        blob = new.export_data(e)
        refs = T.find_selfrefs(blob, e.off)
        total += len(refs)
    old_total = sum(len(T.find_selfrefs(orig.export_data(e), e.off)) for e in orig.exports if e.size > 0)
    check(total == old_total, 'inline bulk offsets relocated: %d self-referencing offsets before and after' % total)
    # unchanged exports: data identical modulo relocated offsets
    changed = set(x[4] for x in expected.values())
    diff = 0
    for a, b in zip(orig.exports, new.exports):
        if a.index in changed or a.size <= 0:
            continue
        da, db = bytearray(orig.export_data(a)), bytearray(new.export_data(b))
        for p in T.find_selfrefs(da, a.off):
            struct.pack_into('<i', da, p, 0)
        for p in T.find_selfrefs(db, b.off):
            struct.pack_into('<i', db, p, 0)
        diff += da != db
    check(diff == 0, 'all %d unchanged exports identical (modulo relocated bulk offsets)' % (len(orig.exports) - len(changed)))
    # every texture/lightmap in the new package still parses with correct inline positions
    okc = 0
    allt = 0
    for e, t in T.iter_textures(new, ('Texture2D', 'LightMapTexture2D', 'ShadowMapTexture2D')):
        allt += 1
        okc += all(m.offset >= e.off and new.data[m.offset:m.offset + len(m.data)] == m.data for m in t.mips if m.data is not None)
    check(okc == allt, '%d/%d textures in the patched package: inline mip offsets point at their payload' % (okc, allt))
    check(new.texture_allocations == orig.texture_allocations, 'TextureAllocations unchanged (resident 64px tail preserved)')
    # re-export decodes the 2x image == nearest 2x of original decode
    op = want[2]
    w0, h0, rgba0 = read_png(os.path.join(man_dir, ents[op]['png']))
    e = new.exports[expected[op][4]]
    t = T.Texture(new, e)
    rgba1 = T.decode_to_rgba(t.fmt, t.mip_bytes(0, cooked), t.mips[0].w, t.mips[0].h)
    check(rgba1 == nearest2x_rgba(rgba0, w0, h0), '%s: decoded new top mip == exact 2x nearest of exported PNG' % op)
    # other packages containing the textures
    for fn in SMALL:
        changed_md5 = md5(os.path.join(cooked, fn)) != md5_before[fn]
        print('    %s modified: %s' % (fn, changed_md5))
    # TOC
    lines = open(toc, 'rb').read().decode('latin-1').split('\r\n')
    geo_line = [l for l in lines if l.lower().endswith('pve_baths_geo.upk ' + md5(geo))]
    hd_line = [l for l in lines if '\\OMDU_HD.tfc ' in l]
    self_line = [l for l in lines if l.endswith('PCConsoleTOC.txt 0')]
    check(len(geo_line) == 1 and geo_line[0].startswith('%d 0 ' % os.path.getsize(geo)), 'TOC updated for PvE_Baths_Geo.upk: %s' % geo_line[:1])
    check(len(hd_line) == 1 and hd_line[0] == '%d 0 ..\\SpitfireGame\\CookedPCConsole\\OMDU_HD.tfc %s' % (os.path.getsize(hd), md5(hd)), 'TOC line added: %s' % hd_line[:1])
    check(self_line and self_line[0].split()[0] == str(os.path.getsize(toc)), 'TOC self-size line updated: %s' % self_line[:1])
    # idempotent
    tiles2x.append(rgba1 and (t.mips[0].w, t.mips[0].h, rgba1))
    snap = {fn: md5(os.path.join(cooked, fn)) for fn in SMALL + ['OMDU_HD.tfc']}
    snap['toc'] = md5(toc)
    T.main(['inject', game, '--manifest', mpath, '--dds-dir', dds_dir, '--backup-dir', bdir])
    snap2 = {fn: md5(os.path.join(cooked, fn)) for fn in SMALL + ['OMDU_HD.tfc']}
    snap2['toc'] = md5(toc)
    check(snap == snap2, 'second inject run produces byte-identical results (starts from backups)')
    # restore
    T.main(['restore', game, '--backup-dir', bdir])
    ok = all(md5(os.path.join(cooked, fn)) == md5_before[fn] for fn in SMALL) and md5(os.path.join(cooked, DUP)) == md5_before[SMALL[0]] and md5(toc) == toc_before and not os.path.exists(hd)
    check(ok, 'restore brings back original package/TOC md5s and removes OMDU_HD.tfc')
    # refuse to back up an already patched file without backup
    T.main(['inject', game, '--manifest', mpath, '--dds-dir', dds_dir, '--backup-dir', bdir])
    try:
        T.main(['inject', game, '--manifest', mpath, '--dds-dir', dds_dir, '--backup-dir', os.path.join(WORK, 'backup_empty')])
        refused = False
    except SystemExit:
        refused = True
    check(refused, 'inject refuses to back up an already patched package')
    T.main(['restore', game, '--backup-dir', bdir])
    return expected


tiles2x = []


def contact_sheet(man_dir, man, game):
    print('[3b] contact sheet')
    tiles = list(tiles2x)
    for t in man['textures'][:20]:
        w, h, rgba = read_png(os.path.join(man_dir, t['png']))
        tiles.append((w, h, rgba))
    # real data from the real lighting TFC and real inline mips (not synthetic)
    pkg = T.Package(os.path.join(game, COOKED, 'PvE_Baths.upk'))
    cooked = os.path.join(game, COOKED)
    n = 0
    for e, t in T.iter_textures(pkg, ('LightMapTexture2D',)):
        if n >= 6:
            break
        m = t.mips[0]
        if m.flags & T.BULK_SEPARATE_FILE:
            tiles.append((m.w, m.h, T.decode_to_rgba(t.fmt, t.mip_bytes(0, cooked), m.w, m.h)))
            n += 1
    for fn in ('PvE_Baths.upk', 'pawn_guardianscurvy_SF.upk'):
        pkg = T.Package(os.path.join(game, COOKED, fn))
        for e, t in T.iter_textures(pkg):
            if t.lodgroup == 'TEXTUREGROUP_UI' and t.mips[0].w >= 64:
                m = t.mips[0]
                tiles.append((m.w, m.h, T.decode_to_rgba(t.fmt, m.data, m.w, m.h)))
    S, cols = 128, 8
    rows = (len(tiles) + cols - 1) // cols
    W, H = cols * S, rows * S
    sheet = bytearray(W * H * 4)
    for k, (w, h, rgba) in enumerate(tiles):
        ox, oy = (k % cols) * S, (k // cols) * S
        for y in range(S):
            sy = y * h // S
            for x in range(S):
                sx = x * w // S
                q = (sy * w + sx) * 4
                px = bytearray(rgba[q:q + 4])
                px[3] = 255
                o = ((oy + y) * W + ox + x) * 4
                sheet[o:o + 4] = px
    os.makedirs(os.path.dirname(CONTACT), exist_ok=True)
    T.write_png(CONTACT, bytes(sheet), W, H)
    print('    %d tiles -> %s' % (len(tiles), CONTACT))


def test_fallbacks(game):
    print('[4] pure-Python fallbacks (no python-lzo, no numpy)')
    lz, npm = T._lzo, T.np
    T._lzo, T.np = None, None
    try:
        t0 = time.time()
        p = T.Package(os.path.join(game, COOKED, 'pawn_guardianscurvy_SF.upk'))
        T._lzo, T.np = lz, npm
        q = T.Package(os.path.join(game, COOKED, 'pawn_guardianscurvy_SF.upk'))
        T._lzo, T.np = None, None
        check(p.data == q.data, 'pure-Python LZO package decompression identical (%.1fs for %d KB)' % (time.time() - t0, len(p.data) >> 10))
        d = os.urandom(1000) * 100
        ch = T.make_compressed_chunk(d)
        check(T.read_compressed_chunk(ch, 0, T.COMPRESS_LZO)[0] == d and lz.decompress(ch[24:], False, len(d)) == d,
              'fallback TFC chunk (stored LZO1X) readable by python-lzo')
    finally:
        T._lzo, T.np = lz, npm


def main():
    t0 = time.time()
    test_lzo()
    game = setup()
    test_roundtrip(game)
    man_dir, man = test_export(game)
    test_inject(game, man_dir, man)
    contact_sheet(man_dir, man, game)
    test_fallbacks(game)
    print('\n%s: %d failures (%.0fs)' % ('OK' if not FAILS else 'FAILED', len(FAILS), time.time() - t0))
    for f in FAILS:
        print('  - ' + f)
    sys.exit(1 if FAILS else 0)


if __name__ == '__main__':
    main()
