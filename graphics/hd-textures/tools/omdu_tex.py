#!/usr/bin/env python3
"""omdu_tex.py - Texture export / inject tool for Orcs Must Die! Unchained (UE3, PC cooked).

Package format: UE3 FileVersion 870, LicenseeVersion 0, EngineVersion 20430, CookerVersion 136.

Subcommands
  list    <pkg>                                   list Texture2D exports
  export  <gamedir> <pkg...> --out DIR            decode top mips to PNG + manifest.json
  inject  <gamedir> --manifest M --dds-dir D --backup-dir B
  restore <gamedir> --backup-dir B

<gamedir> is the folder that contains SpitfireGame\\ and Binaries\\.

Dependencies: Python 3.8+. Optional: python-lzo (fast LZO; a pure-Python LZO1X
fallback is built in), numpy (fast DXT decode; pure-Python fallback built in).
"""
import argparse
import fnmatch
import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import zlib

try:
    import lzo as _lzo  # python-lzo
except Exception:  # pragma: no cover
    _lzo = None
try:
    import numpy as np
except Exception:  # pragma: no cover
    np = None

TOOL_VERSION = 1
PKG_TAG = 0x9E2A83C1
PKG_STORE_COMPRESSED = 0x02000000
COMPRESS_ZLIB = 1
COMPRESS_LZO = 2
CHUNK_BLOCK = 0x20000  # 128 KB, UE3 LOADING_COMPRESSION_CHUNK_SIZE

# FUntypedBulkData flags
BULK_SEPARATE_FILE = 0x01
BULK_ZLIB = 0x02
BULK_LZO = 0x10
BULK_UNUSED = 0x20

HD_TFC_BASE = 'OMDU_HD'
TFC_MAX = 2_000_000_000  # bulk offsets are int32: roll over to OMDU_HD_2.tfc etc.
COOKED_REL = os.path.join('SpitfireGame', 'CookedPCConsole')
TOC_REL = os.path.join('SpitfireGame', 'PCConsoleTOC.txt')
BACKUP_INDEX = 'omdu_backup.json'

SKIP_LODGROUP_KEYS = ('UI', 'LIGHTMAP', 'SHADOWMAP', 'EFFECTS', 'RENDERTARGET', 'COLORLOOKUPTABLE',
                      'LIGHTANDSHADOWMAP', 'MOBILEFLATTENED', 'IMAGEBASEDREFLECTION', 'BOKEH')
DECODABLE = ('PF_DXT1', 'PF_DXT3', 'PF_DXT5', 'PF_A8R8G8B8', 'PF_G8')
# texture format -> DDS format the upscaler must produce for injection
DDS_TARGET = {'PF_DXT1': 'BC1_UNORM', 'PF_DXT5': 'BC3_UNORM', 'PF_A8R8G8B8': 'B8G8R8A8_UNORM', 'PF_G8': 'R8_UNORM'}


class ToolError(Exception):
    pass


def log(*a):
    print(*a, flush=True)


# ----------------------------------------------------------------------------------------------
# LZO1X (python-lzo if present, else pure Python)
# ----------------------------------------------------------------------------------------------

def _lzo1x_decompress_py(src, out_len):
    src = bytes(src)
    out = bytearray()
    ip = 0
    n = len(src)

    def ext(ip, base):
        t = 0
        while src[ip] == 0:
            t += 255
            ip += 1
        return t + base + src[ip], ip + 1

    state = 0  # literals copied by last instruction (0..3, 4 = long literal run)
    if src[0] > 17:
        t = src[0] - 17
        ip = 1
        out += src[ip:ip + t]
        ip += t
        state = 4 if t >= 4 else t
    while ip < n:
        t = src[ip]
        ip += 1
        if t < 16:
            if state == 0:  # literal run
                if t == 0:
                    t, ip = ext(ip, 15)
                t += 3
                out += src[ip:ip + t]
                ip += t
                state = 4
                continue
            if state == 4:  # M1 after a long literal run: 3-byte match, far distance
                dist = 1 + 0x0800 + (t >> 2) + (src[ip] << 2)
                ip += 1
                ln = 3
            else:  # M1 short match
                dist = 1 + (t >> 2) + (src[ip] << 2)
                ip += 1
                ln = 2
            s = t & 3
        elif t >= 64:  # M2
            dist = 1 + ((t >> 2) & 7) + (src[ip] << 3)
            ip += 1
            ln = (t >> 5) + 1
            s = t & 3
        elif t >= 32:  # M3
            ln = t & 31
            if ln == 0:
                ln, ip = ext(ip, 31)
            ln += 2
            v = src[ip] | (src[ip + 1] << 8)
            ip += 2
            dist = 1 + (v >> 2)
            s = v & 3
        else:  # M4 (16..31)
            dist = (t & 8) << 11
            ln = t & 7
            if ln == 0:
                ln, ip = ext(ip, 7)
            ln += 2
            v = src[ip] | (src[ip + 1] << 8)
            ip += 2
            dist += v >> 2
            if dist == 0:
                break  # end of stream
            dist += 0x4000
            s = v & 3
        start = len(out) - dist
        if start < 0:
            raise ToolError('LZO: bad match distance')
        if dist >= ln:
            out += out[start:start + ln]
        else:
            for k in range(ln):
                out.append(out[start + k])
        if s:
            out += src[ip:ip + s]
            ip += s
        state = s
    if len(out) != out_len:
        raise ToolError('LZO: size mismatch %d != %d' % (len(out), out_len))
    return bytes(out)


def _lzo1x_store_py(data):
    """Valid LZO1X stream consisting of one literal run + end marker (no compression)."""
    n = len(data)
    if n == 0:
        return b'\x11\x00\x00'
    if n <= 238:
        head = bytes([17 + n])
    else:
        rest = n - 18
        k = (rest - 1) // 255
        head = b'\x00' + b'\x00' * k + bytes([rest - 255 * k])
    return head + bytes(data) + b'\x11\x00\x00'


def lzo_decompress(data, out_len):
    if _lzo is not None:
        return _lzo.decompress(bytes(data), False, out_len)
    return _lzo1x_decompress_py(data, out_len)


def lzo_compress(data):
    if _lzo is not None:
        return _lzo.compress(bytes(data), 1, False)  # LZO1X-1, no python-lzo header
    return _lzo1x_store_py(data)


def read_compressed_chunk(buf, off, method):
    """UE3 FCompressedChunkHeader + block table + blocks. Returns (data, bytes_consumed)."""
    tag, block, csize, usize = struct.unpack_from('<IIII', buf, off)
    if tag != PKG_TAG:
        raise ToolError('bad compressed chunk tag %08x at %d' % (tag, off))
    nb = (usize + block - 1) // block if usize else 0
    p = off + 16
    blocks = [struct.unpack_from('<ii', buf, p + 8 * i) for i in range(nb)]
    p += 8 * nb
    out = bytearray()
    for c, u in blocks:
        d = buf[p:p + c]
        p += c
        if method == COMPRESS_LZO:
            out += lzo_decompress(d, u)
        elif method == COMPRESS_ZLIB:
            out += zlib.decompress(d)
        else:
            raise ToolError('unsupported compression %d' % method)
    if len(out) != usize:
        raise ToolError('chunk size mismatch')
    return bytes(out), p - off


def make_compressed_chunk(data, method=COMPRESS_LZO, block=CHUNK_BLOCK):
    blocks = []
    for i in range(0, len(data), block):
        u = data[i:i + block]
        c = lzo_compress(u) if method == COMPRESS_LZO else zlib.compress(u)
        blocks.append((c, len(u)))
    hdr = struct.pack('<IIii', PKG_TAG, block, sum(len(c) for c, _ in blocks), len(data))
    tab = b''.join(struct.pack('<ii', len(c), u) for c, u in blocks)
    return hdr + tab + b''.join(c for c, _ in blocks)


# ----------------------------------------------------------------------------------------------
# binary helpers
# ----------------------------------------------------------------------------------------------

class Reader:
    def __init__(self, b, o=0):
        self.b = b
        self.o = o

    def i32(self):
        v = struct.unpack_from('<i', self.b, self.o)[0]
        self.o += 4
        return v

    def u32(self):
        v = struct.unpack_from('<I', self.b, self.o)[0]
        self.o += 4
        return v

    def u64(self):
        v = struct.unpack_from('<Q', self.b, self.o)[0]
        self.o += 8
        return v

    def raw(self, n):
        v = bytes(self.b[self.o:self.o + n])
        self.o += n
        return v

    def fstring_raw(self):
        """Returns (str, raw bytes incl. length)."""
        st = self.o
        n = self.i32()
        if n == 0:
            s = ''
        elif n > 0:
            s = bytes(self.b[self.o:self.o + n - 1]).decode('latin-1')
            self.o += n
        else:
            s = bytes(self.b[self.o:self.o - 2 * n - 2]).decode('utf-16-le')
            self.o += -2 * n
        return s, bytes(self.b[st:self.o])


def fstring_bytes(s):
    try:
        e = s.encode('ascii') + b'\x00'
        return struct.pack('<i', len(e)) + e
    except UnicodeEncodeError:
        e = s.encode('utf-16-le') + b'\x00\x00'
        return struct.pack('<i', -(len(e) // 2)) + e


def find_selfrefs(blob, base):
    """Positions p in blob where an int32 at p equals base+p+4 and the 12 bytes before it look
    like an inline FUntypedBulkData header (flags, count, sizeOnDisk). UE3 writes
    BulkDataOffsetInFile as the absolute file position of the inline payload, so these must be
    relocated whenever an export moves."""
    n = len(blob)
    cands = []
    if n < 16:
        return cands
    if np is not None:
        for k in range(4):
            cnt = (n - k) // 4
            if cnt <= 0:
                continue
            v = np.frombuffer(blob, dtype='<i4', count=cnt, offset=k).astype(np.int64)
            pos = k + 4 * np.arange(cnt, dtype=np.int64)
            hit = np.nonzero(v == base + pos + 4)[0]
            cands.extend(int(pos[h]) for h in hit)
    else:
        lo, hi = base + 4, base + n + 4
        for top in range((lo >> 16), (hi >> 16) + 1):
            pat = struct.pack('<H', top & 0xFFFF)
            j = blob.find(pat, 2)
            while j != -1:
                p = j - 2
                if p + 4 <= n and struct.unpack_from('<i', blob, p)[0] == base + p + 4:
                    cands.append(p)
                j = blob.find(pat, j + 1)
    out = []
    for p in sorted(set(cands)):
        if p < 12:
            continue
        fl, cnt, sz = struct.unpack_from('<Iii', blob, p - 12)
        if fl & BULK_SEPARATE_FILE or fl & 0xFFFF0000 or cnt < 0 or sz < 0 or p + 4 + sz > n:
            continue
        out.append(p)
    return out


def md5_file(path):
    h = hashlib.md5()
    with open(path, 'rb') as f:
        for blk in iter(lambda: f.read(1 << 22), b''):
            h.update(blk)
    return h.hexdigest()


# ----------------------------------------------------------------------------------------------
# package
# ----------------------------------------------------------------------------------------------

class Export:
    __slots__ = ('index', 'cls', 'sup', 'outer', 'name_idx', 'name_num', 'size', 'off', 'entry', 'entry_pos')


class Package:
    """UE3 v870 package. `data` is the logical (uncompressed) file image."""

    def __init__(self, path):
        self.path = path
        with open(path, 'rb') as f:
            raw = f.read()
        self._parse_summary(raw)
        if self.chunks:
            buf = bytearray(max(c[0] + c[1] for c in self.chunks))
            first = min(c[0] for c in self.chunks)
            buf[:first] = raw[:first]
            for uo, us, co, cs in self.chunks:
                d, used = read_compressed_chunk(raw, co, self.compression)
                if len(d) != us or used != cs:
                    raise ToolError('%s: chunk size mismatch' % path)
                buf[uo:uo + us] = d
            self.data = bytes(buf)
        else:
            self.data = raw
        self._parse_tables()

    # --- summary -------------------------------------------------------------------------------
    def _parse_summary(self, raw):
        r = Reader(raw)
        if r.u32() != PKG_TAG:
            raise ToolError('%s: not a UE3 package' % self.path)
        vv = r.u32()
        self.file_version, self.licensee_version = vv & 0xFFFF, vv >> 16
        if self.file_version != 870:
            raise ToolError('%s: FileVersion %d unsupported (need 870)' % (self.path, self.file_version))
        self.total_header_size = r.i32()
        self.folder_name, self.folder_raw = r.fstring_raw()
        self.package_flags = r.u32()
        self.name_count = r.i32(); self.name_offset = r.i32()
        self.export_count = r.i32(); self.export_offset = r.i32()
        self.import_count = r.i32(); self.import_offset = r.i32()
        self.depends_offset = r.i32()
        self.ie_guids_offset = r.i32(); self.import_guids_count = r.i32(); self.export_guids_count = r.i32()
        self.thumbnail_offset = r.i32()
        self.guid = r.raw(16)
        self.generations = [(r.i32(), r.i32(), r.i32()) for _ in range(r.i32())]
        self.engine_version = r.i32()
        self.cooker_version = r.i32()
        self.compression = r.u32()
        self.chunks = [(r.i32(), r.i32(), r.i32(), r.i32()) for _ in range(r.i32())]
        self.package_source = r.u32()
        self.additional_packages = [r.fstring_raw()[1] for _ in range(r.i32())]
        self.texture_allocations = []
        for _ in range(r.i32()):
            sx, sy, nm, fmt, fl = (r.i32() for _ in range(5))
            idx = [r.i32() for _ in range(r.i32())]
            self.texture_allocations.append([sx, sy, nm, fmt, fl, idx])
        self.summary_end = r.o
        self.summary_raw = raw[:r.o]

    def build_summary(self, store_chunks=False, **ov):
        g = lambda k: ov.get(k, getattr(self, k))  # noqa: E731
        out = bytearray()
        out += struct.pack('<IIi', PKG_TAG, self.file_version | (self.licensee_version << 16), g('total_header_size'))
        out += self.folder_raw
        out += struct.pack('<I', g('package_flags'))
        out += struct.pack('<11i', g('name_count'), g('name_offset'), g('export_count'), g('export_offset'),
                           g('import_count'), g('import_offset'), g('depends_offset'), g('ie_guids_offset'),
                           g('import_guids_count'), g('export_guids_count'), g('thumbnail_offset'))
        out += self.guid
        out += struct.pack('<i', len(self.generations))
        for gen in self.generations:
            out += struct.pack('<3i', *gen)
        out += struct.pack('<iiI', self.engine_version, self.cooker_version, g('compression'))
        ch = g('chunks') if store_chunks else []
        out += struct.pack('<i', len(ch))
        for c in ch:
            out += struct.pack('<4i', *c)
        out += struct.pack('<I', self.package_source)
        out += struct.pack('<i', len(self.additional_packages))
        for a in self.additional_packages:
            out += a
        ta = g('texture_allocations')
        out += struct.pack('<i', len(ta))
        for sx, sy, nm, fmt, fl, idx in ta:
            out += struct.pack('<6i', sx, sy, nm, fmt, fl, len(idx))
            out += struct.pack('<%di' % len(idx), *idx)
        return bytes(out)

    # --- tables --------------------------------------------------------------------------------
    def _parse_tables(self):
        d = self.data
        r = Reader(d, self.name_offset)
        self.names = []
        self.name_flags = []
        for _ in range(self.name_count):
            s, _raw = r.fstring_raw()
            self.names.append(s)
            self.name_flags.append(r.u64())
        if r.o != self.import_offset:
            raise ToolError('name table end %d != ImportOffset %d' % (r.o, self.import_offset))
        self.name_lookup = {}
        for i, s in enumerate(self.names):
            self.name_lookup.setdefault(s.lower(), i)
        self.imports = []
        for _ in range(self.import_count):
            cp, cpn, cn, cnn, outer, on, onn = struct.unpack_from('<iiiiiii', d, r.o)
            r.o += 28
            self.imports.append((self.names[cn], outer, self.fname(on, onn)))
        if r.o != self.export_offset:
            raise ToolError('import table end != ExportOffset')
        self.exports = []
        for i in range(self.export_count):
            st = r.o
            e = Export()
            e.index = i
            e.cls, e.sup, e.outer, e.name_idx, e.name_num = (r.i32() for _ in range(5))
            r.i32(); r.u64()  # archetype, object flags
            e.entry_pos = r.o - st
            e.size = r.i32(); e.off = r.i32()
            r.u32()  # export flags
            nn = r.i32(); r.o += 4 * nn
            r.o += 16 + 4  # package guid, package flags
            e.entry = d[st:r.o]
            self.exports.append(e)
        if r.o != self.depends_offset:
            raise ToolError('export table end %d != DependsOffset %d' % (r.o, self.depends_offset))
        if self.thumbnail_offset:
            raise ToolError('packages with a thumbnail table are not supported')
        if not (self.depends_offset <= self.ie_guids_offset <= self.total_header_size):
            raise ToolError('unexpected header layout')

    def fname(self, idx, num):
        s = self.names[idx]
        return s if num == 0 else '%s_%d' % (s, num - 1)

    def export_name(self, e):
        return self.fname(e.name_idx, e.name_num)

    def class_name(self, e):
        c = e.cls
        if c == 0:
            return 'Class'
        if c < 0:
            return self.imports[-c - 1][2]
        return self.export_name(self.exports[c - 1])

    def object_path(self, e):
        parts = [self.export_name(e)]
        seen = 0
        while e.outer > 0 and seen < 64:
            e = self.exports[e.outer - 1]
            parts.append(self.export_name(e))
            seen += 1
        if e.outer < 0:
            parts.append(self.imports[-e.outer - 1][2])
        if len(parts) == 1:  # top-level object owned by this package
            parts.append(os.path.splitext(os.path.basename(self.path))[0])
        return '.'.join(reversed(parts))

    def export_data(self, e):
        return self.data[e.off:e.off + e.size]

    def find_name(self, s):
        return self.name_lookup.get(s.lower())

    # --- save ----------------------------------------------------------------------------------
    def save_uncompressed(self, path, new_exports=None, new_names=(), texture_allocations=None):
        """Write the package uncompressed. new_exports: {export index: (blob, [selfref positions])}.
        Unchanged exports keep their bytes, but inline bulk-data offsets are relocated.
        GUID, Generations, PackageSource, AdditionalPackagesToCook are kept."""
        new_exports = new_exports or {}
        d = self.data
        names_blob = bytearray(d[self.name_offset:self.import_offset])
        for s, fl in new_names:
            names_blob += fstring_bytes(s) + struct.pack('<Q', fl)
        imports_blob = d[self.import_offset:self.export_offset]
        tail_hdr = d[self.depends_offset:self.total_header_size]  # depends map + import/export guids
        ta = self.texture_allocations if texture_allocations is None else texture_allocations
        fl = self.package_flags & ~PKG_STORE_COMPRESSED
        summ_len = len(self.build_summary(package_flags=fl, compression=0, texture_allocations=ta))
        name_off = summ_len
        imp_off = name_off + len(names_blob)
        exp_off = imp_off + len(imports_blob)
        exp_tab_len = self.depends_offset - self.export_offset
        dep_off = exp_off + exp_tab_len
        shift = dep_off - self.depends_offset
        ieg_off = self.ie_guids_offset + shift
        hdr_size = self.total_header_size + shift
        live = sorted((e for e in self.exports if e.size > 0), key=lambda e: e.off)
        first = live[0].off if live else self.total_header_size
        pre_gap = d[self.total_header_size:first]
        pos = hdr_size + len(pre_gap)
        mv = memoryview(d)
        placed = {}
        body = []
        last_end = first
        for e in live:
            if e.off < last_end:
                raise ToolError('overlapping exports')
            if e.off > last_end:  # keep gaps verbatim
                body.append((None, mv[last_end:e.off]))
                pos += e.off - last_end
            if e.index in new_exports:
                blob, refs = new_exports[e.index]
                blob = bytearray(blob)
                for p in refs:
                    struct.pack_into('<i', blob, p, pos + p + 4)
            else:
                blob = mv[e.off:e.off + e.size]
                if pos != e.off:
                    blob = bytearray(blob)
                    for p in find_selfrefs(blob, e.off):
                        struct.pack_into('<i', blob, p, pos + p + 4)
            placed[e.index] = (pos, len(blob))
            body.append((e, blob))
            pos += len(blob)
            last_end = e.off + e.size
        trailing = d[last_end:]
        exp_tab = bytearray()
        for e in self.exports:
            ent = bytearray(e.entry)
            if e.index in placed:
                struct.pack_into('<ii', ent, e.entry_pos, placed[e.index][1], placed[e.index][0])
            exp_tab += ent
        summary = self.build_summary(
            package_flags=fl, compression=0, texture_allocations=ta, total_header_size=hdr_size,
            name_count=self.name_count + len(new_names), name_offset=name_off, import_offset=imp_off,
            export_offset=exp_off, depends_offset=dep_off, ie_guids_offset=ieg_off)
        assert len(summary) == summ_len
        tmp = path + '.omdu_tmp'
        h = hashlib.md5()
        with open(tmp, 'wb') as f:
            for part in [summary, names_blob, imports_blob, exp_tab, tail_hdr, pre_gap] + [b for _, b in body] + [trailing]:
                f.write(part)
                h.update(part)
        os.replace(tmp, path)
        return h.hexdigest()


# ----------------------------------------------------------------------------------------------
# Texture2D
# ----------------------------------------------------------------------------------------------

class Prop:
    __slots__ = ('name', 'type', 'tag', 'value')

    def __init__(self, name, type_, tag, value):
        self.name, self.type, self.tag, self.value = name, type_, tag, value


class Mip:
    __slots__ = ('flags', 'count', 'disk_size', 'offset', 'data', 'w', 'h')

    def where(self):
        if self.flags & BULK_UNUSED:
            return 'empty'
        return 'tfc' if self.flags & BULK_SEPARATE_FILE else 'inline'


class Texture:
    def __init__(self, pkg, e):
        self.pkg, self.export = pkg, e
        blob = pkg.export_data(e)
        self.blob = blob
        self.prefix = blob[:4]  # net index
        r = Reader(blob, 4)
        names = pkg.names
        self.props = []
        while True:
            st = r.o
            ni, nn = r.i32(), r.i32()
            n = names[ni]
            if n == 'None':
                self.none_tag = blob[st:r.o]
                break
            t = names[r.i32()]; r.i32()
            size = r.i32(); r.i32()
            if t == 'StructProperty' or t == 'ByteProperty':
                r.o += 8
            if t == 'BoolProperty':
                r.o += 1
                size = 0
            tag = blob[st:r.o]
            self.props.append(Prop(n, t, tag, blob[r.o:r.o + size]))
            r.o += size
        self.src_pos = r.o
        self.src = self._bulk(r)
        self.mips = []
        for _ in range(r.i32()):
            m = self._bulk(r)
            m.w, m.h = r.i32(), r.i32()
            self.mips.append(m)
        self.tail = blob[r.o:]
        self.tail_refs = [p - r.o for p in find_selfrefs(blob, e.off) if p >= r.o]

    def _bulk(self, r):
        m = Mip()
        m.flags, m.count, m.disk_size, m.offset = r.u32(), r.i32(), r.i32(), r.i32()
        m.data = None
        if not (m.flags & (BULK_SEPARATE_FILE | BULK_UNUSED)):
            m.data = bytes(r.b[r.o:r.o + m.disk_size])
            r.o += m.disk_size
        return m

    def prop(self, name, default=None):
        for p in self.props:
            if p.name == name:
                if p.type == 'IntProperty':
                    return struct.unpack('<i', p.value)[0]
                if p.type == 'NameProperty' or (p.type == 'ByteProperty' and len(p.value) == 8):
                    i, n = struct.unpack('<ii', p.value)
                    return self.pkg.fname(i, n)
                if p.type == 'ByteProperty':
                    return p.value[0]
                if p.type == 'BoolProperty':
                    return bool(p.tag[-1])
                return p.value
        return default

    @property
    def fmt(self):
        return self.prop('Format', 'PF_A8R8G8B8')

    @property
    def lodgroup(self):
        return self.prop('LODGroup', 'TEXTUREGROUP_World')

    @property
    def tfc_name(self):
        return self.prop('TextureFileCacheName')

    def top_mip_index(self):
        for i, m in enumerate(self.mips):
            if not (m.flags & BULK_UNUSED) and m.count > 0:
                return i
        return None

    def mip_bytes(self, i, tfc_dir):
        m = self.mips[i]
        if m.flags & BULK_UNUSED:
            raise ToolError('mip %d is empty' % i)
        if m.flags & BULK_SEPARATE_FILE:
            path = find_tfc(tfc_dir, self.tfc_name)
            if not path:
                raise ToolError('TFC %s.tfc not found' % self.tfc_name)
            with open(path, 'rb') as f:
                f.seek(m.offset)
                raw = f.read(m.disk_size)
        else:
            raw = m.data
        if m.flags & BULK_LZO:
            raw, _ = read_compressed_chunk(raw, 0, COMPRESS_LZO)
        elif m.flags & BULK_ZLIB:
            raw, _ = read_compressed_chunk(raw, 0, COMPRESS_ZLIB)
        return raw

    def rebuild(self, new_mips, prop_updates, name_index):
        """new_mips: list of (flags, count, disk_size, offset_or_None, inline_bytes_or_None, w, h);
        offset None = inline self-reference. prop_updates: {name: (type, value bytes)}.
        Returns (blob, selfref positions relative to blob start)."""
        pkg = self.pkg
        out = bytearray(self.prefix)
        done = set()
        for p in self.props:
            if p.name in prop_updates:
                t, v = prop_updates[p.name]
                if len(v) != len(p.value):
                    raise ToolError('property size change not supported')
                out += p.tag + v
                done.add(p.name)
            else:
                out += p.tag + p.value
        for name, (t, v) in prop_updates.items():
            if name in done:
                continue
            out += struct.pack('<iiiiii', name_index(name), 0, name_index(t), 0, len(v), 0) + v
        out += self.none_tag
        refs = []
        s = self.src
        out += struct.pack('<Iii', s.flags, s.count, s.disk_size)
        if s.data is not None:
            refs.append(len(out))
            out += struct.pack('<i', 0) + s.data
        else:
            out += struct.pack('<i', s.offset)
        out += struct.pack('<i', len(new_mips))
        for flags, count, dsz, off, data, w, h in new_mips:
            out += struct.pack('<Iii', flags, count, dsz)
            if off is None:
                refs.append(len(out))
                out += struct.pack('<i', 0) + data
            else:
                out += struct.pack('<i', off)
            out += struct.pack('<ii', w, h)
        base = len(out)
        out += self.tail
        refs += [base + p for p in self.tail_refs]
        return bytes(out), refs


def find_tfc(cooked_dir, name):
    if not name:
        return None
    want = (name + '.tfc').lower()
    try:
        for fn in os.listdir(cooked_dir):
            if fn.lower() == want:
                return os.path.join(cooked_dir, fn)
    except OSError:
        pass
    return None


def iter_textures(pkg, classes=('Texture2D',)):
    for e in pkg.exports:
        if e.size > 0 and pkg.class_name(e) in classes:
            try:
                t = Texture(pkg, e)
            except Exception as ex:
                log('   !! cannot parse %s: %s' % (pkg.object_path(e), ex))
                continue
            yield e, t


def is_normal_map(name, lodgroup):
    n = name.lower()
    return bool(re.search(r'_(n|nm|norm|normal)$', n)) or 'normalmap' in (lodgroup or '').lower()


def skip_reason(tex, name):
    lg = (tex.lodgroup or '').upper()
    for k in SKIP_LODGROUP_KEYS:
        if lg.replace('TEXTUREGROUP_', '') == k or lg.replace('TEXTUREGROUP_', '').startswith(k):
            return 'lodgroup ' + tex.lodgroup
    if max(tex.prop('SizeX', 0), tex.prop('SizeY', 0)) < 128:
        return 'smaller than 128'
    if tex.fmt not in DECODABLE:
        return 'format ' + tex.fmt
    if tex.top_mip_index() is None:
        return 'no mip data'
    return None


def sanitize_object_path(op):
    s = re.sub(r'[^A-Za-z0-9._-]', '_', op)
    if s.split('.')[0].upper() in ('CON', 'PRN', 'AUX', 'NUL') or re.match(r'^(COM|LPT)\d$', s.split('.')[0].upper()):
        s = '_' + s
    return s


# ----------------------------------------------------------------------------------------------
# image decode / PNG
# ----------------------------------------------------------------------------------------------

def _c565(c):
    r, g, b = (c >> 11) & 31, (c >> 5) & 63, c & 31
    return ((r << 3) | (r >> 2), (g << 2) | (g >> 4), (b << 3) | (b >> 2))


def decode_to_rgba(fmt, data, w, h):
    """Returns RGBA bytes (w*h*4)."""
    if fmt in ('PF_DXT1', 'PF_DXT3', 'PF_DXT5'):
        return _decode_dxt_np(fmt, data, w, h) if np is not None else _decode_dxt_py(fmt, data, w, h)
    if fmt == 'PF_A8R8G8B8':
        b = bytearray(data[:w * h * 4])
        b[0::4], b[2::4] = b[2::4], b[0::4]
        return bytes(b)
    if fmt == 'PF_G8':
        g = data[:w * h]
        out = bytearray(w * h * 4)
        out[0::4] = g; out[1::4] = g; out[2::4] = g
        out[3::4] = b'\xff' * (w * h)
        return bytes(out)
    raise ToolError('cannot decode ' + fmt)


def _decode_dxt_np(fmt, data, w, h):
    bw, bh = max(1, (w + 3) // 4), max(1, (h + 3) // 4)
    bs = 8 if fmt == 'PF_DXT1' else 16
    a = np.frombuffer(data, dtype=np.uint8, count=bw * bh * bs).reshape(bw * bh, bs)
    col = a[:, bs - 8:]
    c0 = col[:, 0].astype(np.uint32) | (col[:, 1].astype(np.uint32) << 8)
    c1 = col[:, 2].astype(np.uint32) | (col[:, 3].astype(np.uint32) << 8)
    idx = col[:, 4:8].copy().view('<u4').reshape(-1)

    def rgb(c):
        r, g, b = (c >> 11) & 31, (c >> 5) & 63, c & 31
        return np.stack([(r << 3) | (r >> 2), (g << 2) | (g >> 4), (b << 3) | (b >> 2)], axis=1).astype(np.int32)
    p0, p1 = rgb(c0), rgb(c1)
    four = (c0 > c1)[:, None] if fmt == 'PF_DXT1' else np.ones((len(c0), 1), bool)
    p2 = np.where(four, (2 * p0 + p1) // 3, (p0 + p1) // 2)
    p3 = np.where(four, (p0 + 2 * p1) // 3, 0)
    pal = np.zeros((len(c0), 4, 4), np.uint8)
    pal[:, 0, :3], pal[:, 1, :3], pal[:, 2, :3], pal[:, 3, :3] = p0, p1, p2, p3
    pal[:, :, 3] = 255
    if fmt == 'PF_DXT1':
        pal[:, 3, 3] = np.where(four[:, 0], 255, 0)
    sh = np.arange(16, dtype=np.uint32) * 2
    ci = (idx[:, None] >> sh[None, :]) & 3
    px = np.take_along_axis(pal, ci[:, :, None].astype(np.int64).repeat(4, 2), axis=1)  # (n,16,4)
    if fmt == 'PF_DXT5':
        a0 = a[:, 0].astype(np.int32); a1 = a[:, 1].astype(np.int32)
        bits = np.zeros(len(a0), np.uint64)
        for k in range(6):
            bits |= a[:, 2 + k].astype(np.uint64) << np.uint64(8 * k)
        ai = ((bits[:, None] >> (np.arange(16, dtype=np.uint64) * np.uint64(3))[None, :]) & np.uint64(7)).astype(np.int64)
        apal = np.zeros((len(a0), 8), np.int32)
        apal[:, 0], apal[:, 1] = a0, a1
        big = (a0 > a1)
        for i in range(1, 7):
            apal[:, i + 1] = np.where(big, ((7 - i) * a0 + i * a1) // 7, apal[:, i + 1])
        for i in range(1, 5):
            apal[:, i + 1] = np.where(big, apal[:, i + 1], ((5 - i) * a0 + i * a1) // 5)
        apal[:, 6] = np.where(big, apal[:, 6], 0)
        apal[:, 7] = np.where(big, apal[:, 7], 255)
        px[:, :, 3] = np.take_along_axis(apal, ai, axis=1).astype(np.uint8)
    elif fmt == 'PF_DXT3':
        al = a[:, :8]
        nib = np.stack([al & 15, al >> 4], axis=2).reshape(-1, 16)
        px[:, :, 3] = (nib * 17).astype(np.uint8)
    img = px.reshape(bh, bw, 4, 4, 4).transpose(0, 2, 1, 3, 4).reshape(bh * 4, bw * 4, 4)
    return img[:h, :w].tobytes()


def _decode_dxt_py(fmt, data, w, h):
    bw, bh = max(1, (w + 3) // 4), max(1, (h + 3) // 4)
    W = bw * 4
    out = bytearray(W * bh * 4 * 4)
    bs = 8 if fmt == 'PF_DXT1' else 16
    o = 0
    for by in range(bh):
        for bx in range(bw):
            blk = data[o:o + bs]
            o += bs
            cb = blk[bs - 8:]
            c0, c1, idx = struct.unpack('<HHI', cb)
            p0, p1 = _c565(c0), _c565(c1)
            if c0 > c1 or fmt != 'PF_DXT1':
                pal = [p0 + (255,), p1 + (255,),
                       tuple((2 * x + y) // 3 for x, y in zip(p0, p1)) + (255,),
                       tuple((x + 2 * y) // 3 for x, y in zip(p0, p1)) + (255,)]
            else:
                pal = [p0 + (255,), p1 + (255,), tuple((x + y) // 2 for x, y in zip(p0, p1)) + (255,), (0, 0, 0, 0)]
            alpha = None
            if fmt == 'PF_DXT5':
                a0, a1 = blk[0], blk[1]
                bits = int.from_bytes(blk[2:8], 'little')
                if a0 > a1:
                    ap = [a0, a1] + [((7 - i) * a0 + i * a1) // 7 for i in range(1, 7)]
                else:
                    ap = [a0, a1] + [((5 - i) * a0 + i * a1) // 5 for i in range(1, 5)] + [0, 255]
                alpha = [ap[(bits >> (3 * k)) & 7] for k in range(16)]
            elif fmt == 'PF_DXT3':
                bits = int.from_bytes(blk[:8], 'little')
                alpha = [((bits >> (4 * k)) & 15) * 17 for k in range(16)]
            for k in range(16):
                c = pal[(idx >> (2 * k)) & 3]
                y, x = by * 4 + (k >> 2), bx * 4 + (k & 3)
                q = (y * W + x) * 4
                out[q:q + 4] = bytes(c) if alpha is None else bytes(c[:3]) + bytes([alpha[k]])
    if W == w and bh * 4 == h:
        return bytes(out)
    return b''.join(bytes(out[(y * W) * 4:(y * W + w) * 4]) for y in range(h))


def write_png(path, rgba, w, h):
    stride = w * 4
    raw = b''.join(b'\x00' + rgba[y * stride:(y + 1) * stride] for y in range(h))

    def chunk(t, d):
        return struct.pack('>I', len(d)) + t + d + struct.pack('>I', zlib.crc32(t + d) & 0xFFFFFFFF)
    png = (b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 6, 0, 0, 0)) +
           chunk(b'IDAT', zlib.compress(raw, 6)) + chunk(b'IEND', b''))
    tmp = path + '.tmp'
    with open(tmp, 'wb') as f:
        f.write(png)
    os.replace(tmp, path)


def alpha_used(rgba):
    a = rgba[3::4]
    return a.count(255) != len(a)


# ----------------------------------------------------------------------------------------------
# DDS
# ----------------------------------------------------------------------------------------------

DXGI = {71: 'BC1', 72: 'BC1', 74: 'BC2', 75: 'BC2', 77: 'BC3', 78: 'BC3', 87: 'BGRA8', 91: 'BGRA8', 61: 'R8'}
FMT_FOR_DDS = {'BC1': 'PF_DXT1', 'BC2': 'PF_DXT3', 'BC3': 'PF_DXT5', 'BGRA8': 'PF_A8R8G8B8', 'R8': 'PF_G8'}


def mip_bytes_for(fmt, w, h):
    if fmt in ('PF_DXT1', 'PF_DXT3', 'PF_DXT5'):
        return max(1, (w + 3) // 4) * max(1, (h + 3) // 4) * (8 if fmt == 'PF_DXT1' else 16)
    return w * h * (4 if fmt == 'PF_A8R8G8B8' else 1)


def read_dds(path):
    with open(path, 'rb') as f:
        b = f.read()
    if b[:4] != b'DDS ' or struct.unpack_from('<I', b, 4)[0] != 124:
        raise ToolError('%s: not a DDS file' % path)
    flags, h, w, pitch, depth, mipcount = struct.unpack_from('<6I', b, 8)
    pf_flags, fourcc, bitcount, rm, gm, bm, am = struct.unpack_from('<I4s5I', b, 80)
    caps2 = struct.unpack_from('<I', b, 112)[0]
    off = 128
    kind = None
    if pf_flags & 0x4:  # DDPF_FOURCC
        if fourcc == b'DX10':
            dxgi, dim, misc, arr = struct.unpack_from('<4I', b, 128)
            off = 148
            if dim != 3 or arr not in (0, 1):
                raise ToolError('%s: only plain 2D DDS supported' % path)
            kind = DXGI.get(dxgi)
            if kind is None:
                raise ToolError('%s: unsupported DXGI format %d' % (path, dxgi))
        else:
            kind = {b'DXT1': 'BC1', b'DXT3': 'BC2', b'DXT5': 'BC3'}.get(fourcc)
    elif bitcount == 32 and (rm, gm, bm) == (0xFF0000, 0xFF00, 0xFF):
        kind = 'BGRA8'
    elif bitcount == 8 and (pf_flags & 0x20000 or rm == 0xFF):
        kind = 'R8'
    if kind is None:
        raise ToolError('%s: unsupported DDS pixel format' % path)
    if caps2 & 0x200 or depth > 1:
        raise ToolError('%s: cube/volume DDS not supported' % path)
    fmt = FMT_FOR_DDS[kind]
    n = max(1, mipcount)
    mips = []
    for i in range(n):
        mw, mh = max(1, w >> i), max(1, h >> i)
        sz = mip_bytes_for(fmt, mw, mh)
        if off + sz > len(b):
            raise ToolError('%s: truncated at mip %d' % (path, i))
        mips.append((mw, mh, b[off:off + sz]))
        off += sz
    return fmt, w, h, mips


def ue_mip_dims(fmt, w, h):
    m = 4 if fmt in ('PF_DXT1', 'PF_DXT3', 'PF_DXT5') else 1
    return max(m, w), max(m, h)


# ----------------------------------------------------------------------------------------------
# commands
# ----------------------------------------------------------------------------------------------

def resolve_pkg(gamedir, p):
    if os.path.isfile(p):
        return p
    cooked = os.path.join(gamedir, COOKED_REL)
    for cand in (p, p + '.upk'):
        q = os.path.join(cooked, cand)
        if os.path.isfile(q):
            return q
    want = os.path.basename(p).lower()
    for fn in os.listdir(cooked):
        if fn.lower() in (want, want + '.upk'):
            return os.path.join(cooked, fn)
    raise ToolError('package not found: %s' % p)


def cmd_list(a):
    pkg = Package(a.pkg)
    cooked = os.path.dirname(os.path.abspath(a.pkg))
    log('%s: FileVersion %d/%d Engine %d Cooker %d flags %08x compression %d chunks %d names %d exports %d' % (
        os.path.basename(a.pkg), pkg.file_version, pkg.licensee_version, pkg.engine_version, pkg.cooker_version,
        pkg.package_flags, pkg.compression, len(pkg.chunks), pkg.name_count, pkg.export_count))
    n = 0
    classes = ('Texture2D', 'LightMapTexture2D', 'ShadowMapTexture2D') if a.all_classes else ('Texture2D',)
    for e, t in iter_textures(pkg, classes):
        n += 1
        where = []
        for m in t.mips:
            w = m.where()
            if not where or where[-1][0] != w:
                where.append([w, 0])
            where[-1][1] += 1
        tfc = t.tfc_name
        wh = ' '.join('%s:%d' % (w, c) for w, c in where)
        if tfc and any(m.flags & BULK_SEPARATE_FILE for m in t.mips):
            wh += ' (%s.tfc%s)' % (tfc, '' if find_tfc(cooked, tfc) else ' MISSING')
        log('%5d %-60s %-11s %5dx%-5d %-32s mips %2d %s%s' % (
            e.index, pkg.object_path(e), t.fmt, t.prop('SizeX', 0), t.prop('SizeY', 0), t.lodgroup,
            len(t.mips), wh, '' if pkg.class_name(e) == 'Texture2D' else ' [%s]' % pkg.class_name(e)))
    log('%d textures' % n)


def cmd_export(a):
    gamedir = a.gamedir
    cooked = os.path.join(gamedir, COOKED_REL)
    out = a.out
    os.makedirs(os.path.join(out, 'png'), exist_ok=True)
    mpath = os.path.join(out, 'manifest.json')
    manifest = {'tool': 'omdu_tex', 'version': TOOL_VERSION, 'textures': []}
    if os.path.isfile(mpath) and not a.fresh:
        with open(mpath, 'r', encoding='utf-8') as f:
            manifest = json.load(f)
    entries = {t['object_path'].lower(): t for t in manifest['textures']}
    pkgs = []
    for p in a.packages:
        if any(c in p for c in '*?['):
            hits = sorted(os.path.join(cooked, f) for f in os.listdir(cooked)
                          if fnmatch.fnmatch(f.lower(), os.path.basename(p).lower()))
            if not hits:
                raise ToolError('no package matches: %s' % p)
            pkgs += hits
        else:
            pkgs.append(p)
    if a.all:
        pkgs += sorted(os.path.join(cooked, f) for f in os.listdir(cooked) if f.lower().endswith('.upk'))
    stats = {'png': 0, 'dup': 0, 'skipped': {}, 'errors': 0}
    scanned = set()
    for p in pkgs:
        path = resolve_pkg(gamedir, p)
        pname = os.path.basename(path)
        if pname.lower() in scanned:
            continue
        scanned.add(pname.lower())
        try:
            pkg = Package(path)
        except Exception as ex:
            log('!! %s: %s' % (pname, ex))
            stats['errors'] += 1
            continue
        log('== %s' % pname)
        for e, t in iter_textures(pkg):
            name = pkg.export_name(e)
            why = skip_reason(t, name)
            if why:
                stats['skipped'][why] = stats['skipped'].get(why, 0) + 1
                continue
            op = pkg.object_path(e)
            ti = t.top_mip_index()
            m = t.mips[ti]
            inst = {'package': pname, 'export_name': name, 'export_index': e.index, 'format': t.fmt,
                    'width': m.w, 'height': m.h, 'tfc': t.tfc_name}
            ent = entries.get(op.lower())
            if ent is not None:
                if all(i['package'].lower() != pname.lower() for i in ent['instances']):
                    ent['instances'].append(inst)
                    ent['packages'].append(pname)
                    stats['dup'] += 1
                if ent.get('png'):
                    continue
            try:
                raw = t.mip_bytes(ti, cooked)
                rgba = decode_to_rgba(t.fmt, raw, m.w, m.h)
            except Exception as ex:
                log('   !! %s: %s' % (op, ex))
                stats['errors'] += 1
                if ent is None:
                    stats['skipped']['top mip unavailable'] = stats['skipped'].get('top mip unavailable', 0) + 1
                continue
            sname = sanitize_object_path(op)
            png_rel = 'png/%s.png' % sname
            write_png(os.path.join(out, png_rel), rgba, m.w, m.h)
            stats['png'] += 1
            if ent is None:
                ent = {'package': pname, 'export_name': name, 'object_path': op, 'format': t.fmt,
                       'width': m.w, 'height': m.h, 'size_x': t.prop('SizeX', 0), 'size_y': t.prop('SizeY', 0),
                       'lodgroup': t.lodgroup,
                       'is_normal_map': is_normal_map(name, t.lodgroup), 'has_alpha': alpha_used(rgba),
                       'png': png_rel, 'dds_name': sname + '.dds', 'dds_format': DDS_TARGET.get(t.fmt),
                       'srgb': bool(t.prop('SRGB', True)),
                       'packages': [pname], 'instances': [inst]}
                entries[op.lower()] = ent
                manifest['textures'].append(ent)
            else:
                ent.update(png=png_rel, width=m.w, height=m.h, has_alpha=alpha_used(rgba))
    if a.scan_duplicates:
        # Find every other package that contains the same objects (seekfree cooking duplicates).
        for fn in sorted(os.listdir(cooked)):
            if not fn.lower().endswith('.upk') or fn.lower() in scanned:
                continue
            try:
                pkg = Package(os.path.join(cooked, fn))
            except Exception as ex:
                log('!! %s: %s' % (fn, ex))
                continue
            for e in pkg.exports:
                if pkg.class_name(e) != 'Texture2D':
                    continue
                ent = entries.get(pkg.object_path(e).lower())
                if ent and all(i['package'].lower() != fn.lower() for i in ent['instances']):
                    ent['instances'].append({'package': fn, 'export_name': pkg.export_name(e), 'export_index': e.index})
                    ent['packages'].append(fn)
                    stats['dup'] += 1
    tmp = mpath + '.tmp'
    with open(tmp, 'w', encoding='utf-8') as f:
        json.dump(manifest, f, indent=1)
    os.replace(tmp, mpath)
    log('export: %d PNG written, %d duplicate instances, %d errors, skipped %s' % (
        stats['png'], stats['dup'], stats['errors'], json.dumps(stats['skipped'])))
    return stats


# --- safety / backup -----------------------------------------------------------------------------

def game_running():
    if os.name == 'nt':
        try:
            out = subprocess.run(['tasklist', '/FI', 'IMAGENAME eq SpitfireGame.exe', '/NH'],
                                 capture_output=True, text=True, timeout=30).stdout
        except Exception:
            raise ToolError('could not run tasklist to check for SpitfireGame.exe')
        return 'spitfiregame.exe' in out.lower()
    return False


class Backup:
    def __init__(self, gamedir, bdir):
        self.gamedir, self.bdir = gamedir, bdir
        os.makedirs(bdir, exist_ok=True)
        self.ipath = os.path.join(bdir, BACKUP_INDEX)
        self.index = {'files': {}, 'created': []}
        if os.path.isfile(self.ipath):
            with open(self.ipath, 'r', encoding='utf-8') as f:
                self.index = json.load(f)

    def save(self):
        tmp = self.ipath + '.tmp'
        with open(tmp, 'w', encoding='utf-8') as f:
            json.dump(self.index, f, indent=1)
        os.replace(tmp, self.ipath)

    def bpath(self, rel):
        return os.path.join(self.bdir, rel)

    def ensure(self, rel, check=None):
        """Make sure an original copy of gamedir/rel exists in the backup. Returns the backup path."""
        b = self.bpath(rel)
        info = self.index['files'].get(rel.replace('\\', '/'))
        if info and os.path.isfile(b):
            return b
        src = os.path.join(self.gamedir, rel)
        if check:
            check(src)
        os.makedirs(os.path.dirname(b), exist_ok=True)
        shutil.copy2(src, b + '.tmp')
        m1, m2 = md5_file(src), md5_file(b + '.tmp')
        if m1 != m2:
            raise ToolError('backup verification failed for %s' % rel)
        os.replace(b + '.tmp', b)
        self.index['files'][rel.replace('\\', '/')] = {'size': os.path.getsize(b), 'md5': m1}
        self.save()
        return b

    def restore_all(self):
        n = 0
        for rel in list(self.index['files']):
            b = self.bpath(rel)
            dst = os.path.join(self.gamedir, rel)
            if not os.path.isfile(b):
                raise ToolError('backup missing: %s' % b)
            if os.path.isfile(dst) and md5_file(dst) == self.index['files'][rel]['md5']:
                continue
            shutil.copy2(b, dst + '.omdu_tmp')
            os.replace(dst + '.omdu_tmp', dst)
            n += 1
        for rel in self.index['created']:
            p = os.path.join(self.gamedir, rel)
            if os.path.isfile(p):
                os.remove(p)
                n += 1
        self.index['created'] = []
        self.save()
        return n


def check_not_modified(path):
    try:
        pkg = Package(path)
    except ToolError:
        return
    if pkg.find_name(HD_TFC_BASE) is not None:
        raise ToolError('%s already contains OMDU_HD data but no backup exists; restore the original '
                        'file (e.g. Steam "verify integrity") first' % path)


def check_toc_clean(path):
    with open(path, 'rb') as f:
        if HD_TFC_BASE.lower().encode() in f.read().lower():
            raise ToolError('%s already lists OMDU_HD files but no backup exists' % path)


def toc_rel(rel):
    return '..\\' + rel.replace('/', '\\')


def update_toc(toc_src, toc_dst, changes):
    """changes: {toc path (..\\SpitfireGame\\...): (size, md5)}; adds missing entries."""
    with open(toc_src, 'rb') as f:
        text = f.read().decode('latin-1')
    nl = '\r\n' if '\r\n' in text else '\n'
    lines = text.split(nl)
    if lines and lines[-1] == '':
        lines.pop()
    pending = {k.lower(): (k, v) for k, v in changes.items()}
    self_idx = None
    for i, ln in enumerate(lines):
        parts = ln.split(' ')
        if len(parts) < 4:
            continue
        path = ' '.join(parts[2:-1])
        if path.lower().endswith('\\pcconsoletoc.txt'):
            self_idx = i
        hit = pending.pop(path.lower(), None)
        if hit:
            lines[i] = '%d %s %s %s' % (hit[1][0], parts[1], path, hit[1][1])
    ins = self_idx if self_idx is not None else len(lines)
    for k, (path, (size, md5)) in sorted(pending.items()):
        lines.insert(ins, '%d 0 %s %s' % (size, path, md5))
        ins += 1
        if self_idx is not None:
            self_idx += 1
    # the TOC lists its own size (md5 "0"); iterate until stable
    for _ in range(5):
        body = nl.join(lines) + nl
        if self_idx is None:
            break
        parts = lines[self_idx].split(' ')
        want = len(body.encode('latin-1'))
        if parts[0] == str(want):
            break
        parts[0] = str(want)
        lines[self_idx] = ' '.join(parts)
    data = (nl.join(lines) + nl).encode('latin-1')
    with open(toc_dst + '.omdu_tmp', 'wb') as f:
        f.write(data)
    os.replace(toc_dst + '.omdu_tmp', toc_dst)


# --- inject --------------------------------------------------------------------------------------

class TfcWriter:
    def __init__(self, cooked):
        self.cooked = cooked
        self.files = []  # (name, path, handle)
        self.cur = None
        self.size = 0

    def _open(self):
        n = len(self.files)
        name = HD_TFC_BASE if n == 0 else '%s_%d' % (HD_TFC_BASE, n + 1)
        path = os.path.join(self.cooked, name + '.tfc')
        fh = open(path + '.omdu_tmp', 'wb')
        self.files.append([name, path, fh])
        self.size = 0
        return self.files[-1]

    def write_group(self, chunks):
        """Write all chunks of one texture into the same TFC file. Returns (name, [offsets])."""
        total = sum(len(c) for c in chunks)
        if not self.files or self.size + total > TFC_MAX:
            self._open()
        name, path, fh = self.files[-1]
        offs = []
        for c in chunks:
            offs.append(self.size)
            fh.write(c)
            self.size += len(c)
        return name, offs

    def close(self):
        out = []
        for name, path, fh in self.files:
            fh.close()
            os.replace(path + '.omdu_tmp', path)
            out.append((name, path))
        return out


def prepare_texture(dds_path, fmt_expected):
    fmt, w, h, mips = read_dds(dds_path)
    if fmt != fmt_expected:
        raise ToolError('DDS format %s does not match texture format %s' % (fmt, fmt_expected))
    if w & (w - 1) or h & (h - 1):
        raise ToolError('DDS size %dx%d is not a power of two' % (w, h))
    need = max(w, h).bit_length()
    if len(mips) != need:
        raise ToolError('DDS has %d mips, need full chain of %d' % (len(mips), need))
    return fmt, w, h, mips


def cmd_inject(a):
    if game_running():
        raise ToolError('SpitfireGame.exe is running - close the game first')
    gamedir = os.path.abspath(a.gamedir)
    cooked = os.path.join(gamedir, COOKED_REL)
    with open(a.manifest, 'r', encoding='utf-8') as f:
        manifest = json.load(f)
    bk = Backup(gamedir, a.backup_dir)
    # 1) start from originals (idempotent)
    n = bk.restore_all()
    if n:
        log('restored %d files from backup before injecting' % n)
    for fn in os.listdir(cooked):
        if re.match(r'^%s(_\d+)?\.tfc(\.omdu_tmp)?$' % HD_TFC_BASE, fn, re.I):
            os.remove(os.path.join(cooked, fn))
    # 2) collect work
    work = []  # (entry, dds path)
    for ent in manifest['textures']:
        dds = os.path.join(a.dds_dir, ent.get('dds_name') or sanitize_object_path(ent['object_path']) + '.dds')
        if os.path.isfile(dds):
            work.append((ent, dds))
    if a.only:
        pat = re.compile(a.only, re.I)
        work = [w for w in work if pat.search(w[0]['object_path'])]
    log('inject: %d textures have a DDS' % len(work))
    if not work:
        return {}
    by_pkg = {}
    for ent, dds in work:
        for p in ent['packages']:
            by_pkg.setdefault(p.lower(), (p, []))[1].append((ent, dds))
    # 3) backups first (packages + TOC)
    for key, (p, _) in sorted(by_pkg.items()):
        path = resolve_pkg(gamedir, p)
        bk.ensure(os.path.relpath(path, gamedir), check_not_modified)
    toc_backup = bk.ensure(TOC_REL, check_toc_clean)
    # 4) TFC + packages
    tfc = TfcWriter(cooked)
    bk.index['created'] = [os.path.relpath(os.path.join(cooked, HD_TFC_BASE + '.tfc'), gamedir)]
    bk.save()
    dds_cache = {}
    tfc_cache = {}  # (object path, mip index) -> (tfc name, offset, disk size, count)
    toc_changes = {}
    report = {'packages': 0, 'textures': 0, 'instances': 0, 'failed': []}
    done_tex = set()
    try:
        for key, (p, items) in sorted(by_pkg.items()):
            path = resolve_pkg(gamedir, p)
            rel = os.path.relpath(path, gamedir)
            pkg = Package(bk.bpath(rel))
            pkg.path = path
            want = {ent['object_path'].lower(): (ent, dds) for ent, dds in items}
            new_exports = {}
            new_names = []
            ta = [list(x[:5]) + [list(x[5])] for x in pkg.texture_allocations]
            for e in pkg.exports:
                if e.size <= 0 or pkg.class_name(e) != 'Texture2D':
                    continue
                op = pkg.object_path(e)
                if op.lower() not in want:
                    continue
                ent, dds = want[op.lower()]
                try:
                    tex = Texture(pkg, e)
                    if op.lower() not in dds_cache:
                        dds_cache[op.lower()] = prepare_texture(dds, tex.fmt)
                    fmt, w, h, dmips = dds_cache[op.lower()]
                    if fmt != tex.fmt:
                        raise ToolError('format differs between packages')
                    blob, refs, resident = build_texture(pkg, tex, op, fmt, w, h, dmips, tfc, tfc_cache, new_names)
                except ToolError as ex:
                    log('   !! %s in %s: %s' % (op, p, ex))
                    report['failed'].append({'object_path': op, 'package': p, 'error': str(ex)})
                    continue
                new_exports[e.index] = (blob, refs)
                update_allocations(ta, e.index, resident, tex)
                done_tex.add(op.lower())
                report['instances'] += 1
            if not new_exports:
                continue
            md5 = pkg.save_uncompressed(path, new_exports, new_names, ta)
            toc_changes[toc_rel(rel)] = (os.path.getsize(path), md5)
            report['packages'] += 1
            log('   %s: %d textures patched, saved uncompressed (%d bytes)' % (p, len(new_exports), os.path.getsize(path)))
    finally:
        created = tfc.close()
    bk.index['created'] = [os.path.relpath(pth, gamedir) for _, pth in created]
    bk.save()
    for name, pth in created:
        toc_changes[toc_rel(os.path.relpath(pth, gamedir))] = (os.path.getsize(pth), md5_file(pth))
    update_toc(toc_backup, os.path.join(gamedir, TOC_REL), toc_changes)
    report['textures'] = len(done_tex)
    report['tfc'] = [(n, os.path.getsize(p)) for n, p in created]
    log('inject done: %d textures, %d instances in %d packages, %d failures; TFC %s' % (
        report['textures'], report['instances'], report['packages'], len(report['failed']), report['tfc']))
    return report


def name_ref(pkg, new_names, s, flags_like):
    i = pkg.find_name(s)
    if i is None:
        for k, (nm, _) in enumerate(new_names):
            if nm.lower() == s.lower():
                return pkg.name_count + k
        fl = pkg.name_flags[flags_like] if flags_like is not None else 0x0007001000000000
        new_names.append((s, fl))
        return pkg.name_count + len(new_names) - 1
    return i


def build_texture(pkg, tex, op, fmt, w, h, dmips, tfc, tfc_cache, new_names):
    inl = [m for m in tex.mips if not (m.flags & (BULK_SEPARATE_FILE | BULK_UNUSED))]
    if not inl:
        raise ToolError('texture has no inline mips')
    inline_flags = inl[0].flags
    tfc_src = [m for m in tex.mips if m.flags & BULK_SEPARATE_FILE]
    if tfc_src:
        # streaming texture: mips larger than the original inline tail go to the TFC
        threshold = max(inl[0].w, inl[0].h)
        tfc_flags = tfc_src[0].flags
        if max(w, h) <= threshold:
            raise ToolError('DDS %dx%d is not larger than the inline mip tail (%d)' % (w, h, threshold))
    else:
        threshold = 1 << 30  # non-streaming texture: keep every mip inline
        tfc_flags = BULK_SEPARATE_FILE | BULK_LZO
    need = [i for i, (mw, mh, _) in enumerate(dmips) if max(mw, mh) > threshold and (op.lower(), i) not in tfc_cache]
    if need:
        chunks = [make_compressed_chunk(dmips[i][2]) if tfc_flags & BULK_LZO else dmips[i][2] for i in need]
        name, offs = tfc.write_group(chunks)
        for i, c, off in zip(need, chunks, offs):
            tfc_cache[(op.lower(), i)] = (name, off, len(c), len(dmips[i][2]))
    mips = []
    tfc_name = None
    first_inline = None
    for i, (mw, mh, data) in enumerate(dmips):
        uw, uh = ue_mip_dims(fmt, mw, mh)
        if max(mw, mh) > threshold:
            name, off, dsz, cnt = tfc_cache[(op.lower(), i)]
            if tfc_name and name != tfc_name:
                raise ToolError('mip chain split across TFC files')
            tfc_name = name
            mips.append((tfc_flags, cnt, dsz, off, None, uw, uh))
        else:
            if first_inline is None:
                first_inline = i
            mips.append((inline_flags & ~(BULK_LZO | BULK_ZLIB), len(data), len(data), None, data, uw, uh))
    upd = {}
    for k, v in (('SizeX', w), ('SizeY', h), ('OriginalSizeX', w), ('OriginalSizeY', h),
                 ('MipTailBaseIdx', len(mips) - 1), ('FirstResourceMemMip', first_inline)):
        cur = tex.prop(k)
        if cur is not None or v != 0:
            upd[k] = ('IntProperty', struct.pack('<i', v))
    if tfc_name:
        old = tex.prop('TextureFileCacheName')
        ni = name_ref(pkg, new_names, tfc_name, pkg.find_name(old) if old else None)
        upd['TextureFileCacheName'] = ('NameProperty', struct.pack('<ii', ni, 0))
    blob, refs = tex.rebuild(mips, upd, lambda s: name_ref(pkg, new_names, s, None))
    res = [m for m in mips if m[3] is None]
    resident = (res[0][5], res[0][6], len(res))
    return blob, refs, resident


def update_allocations(ta, idx, resident, tex):
    old = None
    for ent in ta:
        if idx in ent[5]:
            old = ent
            ent[5].remove(idx)
    if old is None:
        return
    key = (resident[0], resident[1], resident[2], old[3], old[4])
    for ent in ta:
        if tuple(ent[:5]) == key:
            ent[5].append(idx)
            ent[5].sort()
            break
    else:
        ta.append(list(key) + [[idx]])
    ta[:] = [e for e in ta if e[5]]


def cmd_restore(a):
    if game_running():
        raise ToolError('SpitfireGame.exe is running - close the game first')
    gamedir = os.path.abspath(a.gamedir)
    bk = Backup(gamedir, a.backup_dir)
    n = bk.restore_all()
    log('restore: %d files restored/removed' % n)
    return n


def main(argv=None):
    ap = argparse.ArgumentParser(description='OMDU texture export/inject (UE3 v870)')
    sp = ap.add_subparsers(dest='cmd', required=True)
    p = sp.add_parser('list', help='list Texture2D exports')
    p.add_argument('pkg')
    p.add_argument('--all-classes', action='store_true', help='include LightMap/ShadowMap textures')
    p = sp.add_parser('export', help='decode textures to PNG + manifest.json')
    p.add_argument('gamedir')
    p.add_argument('packages', nargs='*')
    p.add_argument('--out', required=True)
    p.add_argument('--all', action='store_true', help='export from every .upk in CookedPCConsole')
    p.add_argument('--scan-duplicates', action='store_true',
                   help='also scan all other packages for copies of the exported textures')
    p.add_argument('--fresh', action='store_true', help='ignore an existing manifest.json')
    p = sp.add_parser('inject', help='inject DDS files')
    p.add_argument('gamedir')
    p.add_argument('--manifest', required=True)
    p.add_argument('--dds-dir', required=True)
    p.add_argument('--backup-dir', required=True)
    p.add_argument('--only', help='regex on object_path to limit the injection')
    p = sp.add_parser('restore', help='restore original files from backup')
    p.add_argument('gamedir')
    p.add_argument('--backup-dir', required=True)
    a = ap.parse_args(argv)
    try:
        return {'list': cmd_list, 'export': cmd_export, 'inject': cmd_inject, 'restore': cmd_restore}[a.cmd](a)
    except ToolError as ex:
        log('ERROR: %s' % ex)
        sys.exit(1)


if __name__ == '__main__':
    main()
