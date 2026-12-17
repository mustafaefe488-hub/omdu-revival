"""
OMDU-HD upscale step.

Reads manifest.json + PNGs written by `omdu_tex.py export`, makes 2x textures
and encodes them to DX9 DDS (DXT1/DXT3/DXT5/A8R8G8B8) with texconv.

  colour maps    : [optional 1x deblock model] -> 4x AI model (fp16, tiled)
                   -> Lanczos down to exactly 2x
  alpha channel  : upscaled separately (Lanczos, or the AI model with --alpha-ai),
                   re-thresholded to 0/255 for DXT1 cut-outs
  normal maps    : Lanczos 2x + renormalise (no AI)
  masks/specular : Lanczos 2x (no AI)

Resume: a texture whose DDS already exists and parses correctly is skipped.
Errors are logged and the run continues.

Output (in --work):
  png2x/<name>.png     2x PNG (kept for preview / re-encoding)
  dds/<name>.dds       file for `omdu_tex.py inject`
  results.json         per-texture status (used by preview.py)
  upscale.log          full log, failed.txt list of failures
"""
import argparse
import json
import logging
import os
import re
import struct
import subprocess
import sys
import time
import traceback

import numpy as np
from PIL import Image

Image.MAX_IMAGE_PIXELS = None

# ---------------------------------------------------------------- settings
MAIN_MODEL = "4x-GameAI-2-0.pth"
DEBLOCK_MODEL = "1x-SpongeBC1-Lite.pth"
MIN_SIZE = 32          # textures smaller than this (both sides) are left alone
MAX_OUT = 4096         # never write a texture bigger than this
PAD = 8                # edge padding (source px) so tiling textures stay seamless

# manifest "format" -> (texconv -f value, FourCC expected in the DDS header)
FORMATS = {
    "PF_DXT1": ("BC1_UNORM", b"DXT1"),
    "PF_DXT3": ("BC2_UNORM", b"DXT3"),
    "PF_DXT5": ("BC3_UNORM", b"DXT5"),
    "PF_A8R8G8B8": ("B8G8R8A8_UNORM", None),   # uncompressed 32-bit, no FourCC
}

SKIP_LODGROUP = re.compile(r"lightmap|shadowmap|lightandshadow|rendertarget", re.I)
SKIP_PATH = re.compile(r"lightmap|shadowmap", re.I)
MASK_NAME = re.compile(r"(^|_)(sp|mk|spec|specular|mask|msk|rough|ao|h|height|disp)(\d*)$", re.I)
NORMAL_NAME = re.compile(r"(^|_)(n|nm|nrm|norm|normal|normalmap)(\d*)$", re.I)

log = logging.getLogger("upscale")


def dds_name(object_path):
    """Must match omdu_tex.py: object_path with every non-alphanumeric char -> '_'."""
    return re.sub(r"[^A-Za-z0-9]", "_", object_path)


# ---------------------------------------------------------------- manifest
def load_manifest(path):
    with open(path, "r", encoding="utf-8") as f:
        data = json.load(f)
    if isinstance(data, dict):
        data = data.get("textures") or data.get("items") or []
    return data


def classify(t):
    """Returns 'color', 'normal', 'mask' or ('skip', reason)."""
    obj = t.get("object_path", "")
    lod = (t.get("lodgroup") or "").lower()
    short = obj.split(".")[-1]
    fmt = t.get("format", "")
    if fmt not in FORMATS:
        return "skip", "format %s desteklenmiyor" % fmt
    if SKIP_LODGROUP.search(lod) or SKIP_PATH.search(obj):
        return "skip", "lightmap/shadowmap"
    w, h = int(t.get("width", 0)), int(t.get("height", 0))
    if max(w, h) < MIN_SIZE:
        return "skip", "cok kucuk (%dx%d)" % (w, h)
    if max(w, h) * 2 > MAX_OUT:
        return "skip", "2x boyut %d sinirini asiyor" % MAX_OUT
    if t.get("is_normal_map") or "normalmap" in lod or NORMAL_NAME.search(short):
        return "normal"
    if "specular" in lod or MASK_NAME.search(short):
        return "mask"
    return "color"


def pad_mode(t):
    # World textures usually tile -> wrap the edges, others mirror.
    return "wrap" if "world" in (t.get("lodgroup") or "").lower() else "symmetric"


# ---------------------------------------------------------------- image helpers
def lanczos(arr, w, h):
    """float32 HxWxC (0..1) -> float32 hxwxC, per-channel Lanczos in float precision."""
    chans = [np.asarray(Image.fromarray(np.ascontiguousarray(arr[:, :, c]))
                        .resize((w, h), Image.LANCZOS)) for c in range(arr.shape[2])]
    return np.clip(np.stack(chans, axis=2), 0.0, 1.0).astype(np.float32)


def padded(arr, mode):
    return np.pad(arr, ((PAD, PAD), (PAD, PAD), (0, 0)), mode=mode)


def crop2x(arr):
    p = PAD * 2
    return arr[p:-p, p:-p]


def lanczos2x_padded(arr, mode):
    a = padded(arr, mode)
    return crop2x(lanczos(a, a.shape[1] * 2, a.shape[0] * 2))


def bleed_colors(rgb, valid, iters=24):
    """Fill RGB of invisible (alpha-cut) pixels from visible neighbours so the
    upscaler does not draw dark fringes around cut-outs. Visible pixels are untouched."""
    if valid.all() or not valid.any():
        return rgb
    rgb = rgb.copy()
    valid = valid.copy()
    for _ in range(iters):
        acc = np.zeros_like(rgb)
        cnt = np.zeros(valid.shape, np.float32)
        for dy, dx in ((1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (-1, -1), (1, -1), (-1, 1)):
            v = np.roll(valid, (dy, dx), axis=(0, 1))
            acc += np.roll(rgb, (dy, dx), axis=(0, 1)) * v[..., None]
            cnt += v
        grow = (~valid) & (cnt > 0)
        if not grow.any():
            break
        rgb[grow] = acc[grow] / cnt[grow][:, None]
        valid = valid | grow
    return rgb


def tiled(img, fn, scale, tile, overlap):
    """Run fn (HxWx3 -> sH x sW x3) over overlapping tiles with feathered blending."""
    H, W, C = img.shape
    if H <= tile and W <= tile:
        return fn(img)

    def starts(n):
        if n <= tile:
            return [0]
        step = tile - overlap
        s = list(range(0, n - tile, step))
        s.append(n - tile)
        return s

    def ramp(n_out, at_start, at_end):
        w = np.ones(n_out, np.float32)
        r = overlap * scale
        edge = (np.arange(r, dtype=np.float32) + 0.5) / r
        if not at_start:
            w[:r] = np.minimum(w[:r], edge)
        if not at_end:
            w[-r:] = np.minimum(w[-r:], edge[::-1])
        return w

    out = np.zeros((H * scale, W * scale, C), np.float32)
    wsum = np.zeros((H * scale, W * scale, 1), np.float32)
    ys, xs = starts(H), starts(W)
    for y0 in ys:
        th = min(tile, H)
        wy = ramp(th * scale, y0 == 0, y0 + th >= H)
        for x0 in xs:
            tw = min(tile, W)
            wx = ramp(tw * scale, x0 == 0, x0 + tw >= W)
            res = fn(img[y0:y0 + th, x0:x0 + tw])
            wgt = (wy[:, None] * wx[None, :])[..., None]
            out[y0 * scale:(y0 + th) * scale, x0 * scale:(x0 + tw) * scale] += res * wgt
            wsum[y0 * scale:(y0 + th) * scale, x0 * scale:(x0 + tw) * scale] += wgt
    return out / np.maximum(wsum, 1e-8)


# ---------------------------------------------------------------- models
class Upscaler:
    """Wraps the AI models. With no_ai=True a nearest-neighbour 4x stand-in is used
    (same code path: tiling, padding, Lanczos down to 2x) - for testing."""

    def __init__(self, models_dir, no_ai, use_deblock, cpu, tile, overlap):
        self.no_ai = no_ai
        self.tile, self.overlap = tile, overlap
        self.scale = 4
        self.main = self.deblock = None
        if no_ai:
            log.info("AI kapali (--no-ai): en-yakin-komsu 4x yedek yol kullaniliyor.")
            return
        import torch
        from spandrel import ImageModelDescriptor, ModelLoader
        self.torch = torch
        if not cpu and not torch.cuda.is_available():
            raise SystemExit(3)
        self.device = torch.device("cpu" if cpu else "cuda")
        self.half = not cpu
        if not cpu:
            torch.backends.cudnn.benchmark = True
            log.info("GPU: %s", torch.cuda.get_device_name(0))

        def load(name, want_scale):
            path = os.path.join(models_dir, name)
            desc = ModelLoader().load_from_file(path)
            if not isinstance(desc, ImageModelDescriptor) or desc.scale != want_scale:
                raise RuntimeError("%s beklenen %dx model degil" % (name, want_scale))
            desc.to(self.device).eval()
            if self.half and desc.supports_half:
                desc.half()
            log.info("Model yuklendi: %s (%s, %dx)", name, desc.architecture.name, desc.scale)
            return desc

        self.main = load(MAIN_MODEL, 4)
        if use_deblock:
            if os.path.exists(os.path.join(models_dir, DEBLOCK_MODEL)):
                self.deblock = load(DEBLOCK_MODEL, 1)
            else:
                log.warning("Deblock modeli yok, atlaniyor: %s", DEBLOCK_MODEL)

    def _run(self, desc, scale, img):
        torch = self.torch

        def fn(tile_np):
            t = torch.from_numpy(np.ascontiguousarray(tile_np.transpose(2, 0, 1)))[None]
            t = t.to(self.device, torch.float16 if self.half else torch.float32)
            with torch.inference_mode():
                o = desc(t)
            return o[0].float().clamp_(0, 1).permute(1, 2, 0).cpu().numpy()

        tile = self.tile
        while True:
            try:
                return tiled(img, fn, scale, tile, self.overlap)
            except torch.cuda.OutOfMemoryError:
                torch.cuda.empty_cache()
                if tile <= 128:
                    raise
                tile //= 2
                log.warning("VRAM yetmedi, karo boyutu %d'e dusuruldu", tile)

    def x4(self, rgb):
        if self.no_ai:
            return tiled(rgb, lambda a: a.repeat(4, 0).repeat(4, 1), 4, self.tile, self.overlap)
        if self.deblock is not None:
            rgb = self._run(self.deblock, 1, rgb)
        return self._run(self.main, 4, rgb)


# ---------------------------------------------------------------- per-texture work
def make_2x(t, src, up, alpha_ai):
    """Returns (uint8 HxWx3|4 array, kind)."""
    kind = classify(t)
    im = Image.open(src)
    rgba = np.asarray(im.convert("RGBA"), np.float32) / 255.0
    # trust the PNG too: an alpha channel that is not fully opaque is always kept
    has_alpha = bool(t.get("has_alpha")) or bool((rgba[:, :, 3] < 1.0).any())
    dxt1 = t.get("format") == "PF_DXT1"
    mode = pad_mode(t)
    H, W = rgba.shape[:2]
    rgb, a = rgba[:, :, :3], rgba[:, :, 3:4]

    if kind == "normal":
        n = rgb * 2.0 - 1.0
        length = np.linalg.norm(n, axis=2)
        is_xyz = 0.8 < float(np.median(length)) < 1.2   # skip renormalise for swizzled (DXT5nm) maps
        n2 = lanczos2x_padded(rgb, mode) * 2.0 - 1.0
        if is_xyz:
            n2 /= np.maximum(np.linalg.norm(n2, axis=2, keepdims=True), 1e-6)
        out_rgb = np.clip(n2 * 0.5 + 0.5, 0, 1)
        out_a = lanczos2x_padded(a, mode) if has_alpha else None
    elif kind == "mask":
        out_rgb = lanczos2x_padded(rgb, mode)
        out_a = lanczos2x_padded(a, mode) if has_alpha else None
    else:  # colour
        if has_alpha:
            rgb = bleed_colors(rgb, a[:, :, 0] >= (0.5 if dxt1 else 1.0 / 255))
        p = padded(rgb, mode)
        big = up.x4(p)
        out_rgb = crop2x(lanczos(big, p.shape[1] * 2, p.shape[0] * 2))
        out_a = None
        if has_alpha:
            if alpha_ai and not up.no_ai:
                pa = padded(np.repeat(a, 3, axis=2), mode)
                ab = up.x4(pa).mean(axis=2, keepdims=True)
                out_a = crop2x(lanczos(ab, pa.shape[1] * 2, pa.shape[0] * 2))
            else:
                out_a = lanczos2x_padded(a, mode)

    if out_a is not None and dxt1:
        out_a = (out_a >= 0.5).astype(np.float32)   # DXT1 has 1-bit alpha
    out = out_rgb if out_a is None else np.concatenate([out_rgb, out_a], axis=2)
    assert out.shape[0] == H * 2 and out.shape[1] == W * 2, out.shape
    return (np.clip(out, 0, 1) * 255.0 + 0.5).astype(np.uint8), kind, has_alpha


def texconv_args(t, kind, has_alpha, png, out_dir):
    fmt = FORMATS[t["format"]][0]
    args = ["-nologo", "-y", "-dx9", "-m", "0", "-f", fmt, "--ignore-srgb"]
    if kind in ("normal", "mask") and fmt.startswith("BC"):
        args += ["-bc", "u"]            # uniform weighting: no perceptual colour bias
    if t["format"] == "PF_DXT1" and has_alpha:
        args += ["-at", "0.5", "--keep-coverage", "0.5"]
    if t["format"] in ("PF_DXT3", "PF_DXT5"):
        args += ["-sepalpha"]
    return args + ["-o", out_dir, png]


def check_dds(path, w, h, fourcc):
    """Parse the DDS header; True if it is a plain DX9 DDS of the expected size/format."""
    with open(path, "rb") as f:
        hdr = f.read(128)
    if len(hdr) < 128 or hdr[:4] != b"DDS " or struct.unpack_from("<I", hdr, 4)[0] != 124:
        return False, "DDS basligi gecersiz"
    height, width = struct.unpack_from("<II", hdr, 12)
    mips = struct.unpack_from("<I", hdr, 28)[0]
    pf_flags = struct.unpack_from("<I", hdr, 80)[0]
    cc = hdr[84:88]
    bits = struct.unpack_from("<I", hdr, 88)[0]
    if (width, height) != (w, h):
        return False, "boyut %dx%d, beklenen %dx%d" % (width, height, w, h)
    if cc == b"DX10":
        return False, "DX10 basligi yazilmis (DX9 bekleniyordu)"
    if fourcc is not None and (not pf_flags & 0x4 or cc != fourcc):
        return False, "FourCC %r, beklenen %r" % (cc, fourcc)
    if fourcc is None and bits != 32:
        return False, "32-bit bekleniyordu, %d bulundu" % bits
    return True, "ok (%d mip)" % max(mips, 1)


def encode(texconv, t, kind, has_alpha, png, dds_dir, w2, h2, dds_path):
    cmd = [texconv] + texconv_args(t, kind, has_alpha, png, dds_dir)
    r = subprocess.run(cmd, capture_output=True, text=True, errors="replace")
    if r.returncode != 0 or not os.path.exists(dds_path):
        raise RuntimeError("texconv hata (%d): %s" % (r.returncode, (r.stdout + r.stderr).strip()[-400:]))
    ok, msg = check_dds(dds_path, w2, h2, FORMATS[t["format"]][1])
    if not ok:
        os.remove(dds_path)
        raise RuntimeError("DDS kontrolu: " + msg)
    return msg


# ---------------------------------------------------------------- main
def fmt_time(s):
    s = int(s)
    return "%d sa %02d dk" % (s // 3600, s % 3600 // 60) if s >= 3600 else "%d dk %02d sn" % (s // 60, s % 60)


def main():
    ap = argparse.ArgumentParser(description="OMDU-HD: dokulari 2x buyut ve DDS'e cevir")
    ap.add_argument("--manifest", required=True)
    ap.add_argument("--png-dir", help="PNG klasoru (varsayilan: manifest klasoru)")
    ap.add_argument("--work", required=True, help="cikti klasoru")
    ap.add_argument("--models", default=".", help="model klasoru")
    ap.add_argument("--texconv", help="texconv.exe yolu (yoksa yalnizca PNG yazilir)")
    ap.add_argument("--no-ai", action="store_true", help="AI yerine en-yakin-komsu (test)")
    ap.add_argument("--deblock", action="store_true", help="once 1x SpongeBC1 Lite uygula")
    ap.add_argument("--alpha-ai", action="store_true", help="alfa kanalini da AI ile buyut")
    ap.add_argument("--cpu", action="store_true", help="CUDA olmadan CPU (cok yavas)")
    ap.add_argument("--tile", type=int, default=512)
    ap.add_argument("--overlap", type=int, default=32)
    ap.add_argument("--limit", type=int, default=0, help="en fazla N doku (test)")
    a = ap.parse_args()

    a.work = os.path.abspath(a.work)
    png_dir = os.path.abspath(a.png_dir or os.path.dirname(os.path.abspath(a.manifest)))
    out_png, out_dds = os.path.join(a.work, "png2x"), os.path.join(a.work, "dds")
    for d in (out_png, out_dds):
        os.makedirs(d, exist_ok=True)

    logging.basicConfig(
        level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s",
        handlers=[logging.FileHandler(os.path.join(a.work, "upscale.log"), encoding="utf-8")])

    def say(msg):
        log.info(msg)
        print(msg, flush=True)

    if a.texconv and not os.path.exists(a.texconv):
        say("HATA: texconv bulunamadi: %s" % a.texconv)
        return 2

    textures = load_manifest(a.manifest)
    if a.limit:
        textures = textures[:a.limit]
    say("Manifest: %d doku" % len(textures))

    try:
        up = Upscaler(a.models, a.no_ai, a.deblock, a.cpu, a.tile, a.overlap)
    except SystemExit:
        say("HATA: CUDA (NVIDIA GPU) kullanilamiyor. NVIDIA surucusunu guncelleyip tekrar deneyin.")
        return 3

    res_path = os.path.join(a.work, "results.json")
    results = {}
    if os.path.exists(res_path):
        with open(res_path, encoding="utf-8") as f:
            results = json.load(f)

    def save_results():
        tmp = res_path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(results, f, indent=1)
        os.replace(tmp, res_path)

    total = len(textures)
    n_ok = n_skip = n_fail = n_done_before = 0
    failed = []
    work_px_total = sum(int(t.get("width", 0)) * int(t.get("height", 0)) for t in textures) or 1
    work_px_done = 0
    t0 = time.time()

    for i, t in enumerate(textures, 1):
        obj = t.get("object_path", "?")
        dn = t.get("dds_name") or ""
        name = dn[:-4] if dn.lower().endswith(".dds") else dds_name(obj)
        w, h = int(t.get("width", 0)), int(t.get("height", 0))
        work_px_done += w * h
        png2 = os.path.join(out_png, name + ".png")
        dds = os.path.join(out_dds, name + ".dds")
        src = os.path.join(png_dir, t.get("png", name + ".png"))
        try:
            kind = classify(t)
            if isinstance(kind, tuple):
                results[obj] = {"status": "skip", "reason": kind[1]}
                n_skip += 1
                log.info("ATLA %s: %s", obj, kind[1])
                continue
            fourcc = FORMATS[t["format"]][1]
            if os.path.exists(dds) and check_dds(dds, w * 2, h * 2, fourcc)[0]:
                n_done_before += 1
                results.setdefault(obj, {"status": "ok", "kind": kind, "src": src, "png2x": png2, "dds": dds})
                continue
            if os.path.exists(png2):
                has_alpha = Image.open(png2).mode == "RGBA"
            else:
                arr, kind, has_alpha = make_2x(t, src, up, a.alpha_ai)
                tmp = png2 + ".tmp.png"
                Image.fromarray(arr).save(tmp, compress_level=1)
                os.replace(tmp, png2)
            msg = "png"
            if a.texconv:
                msg = encode(a.texconv, t, kind, has_alpha, png2, out_dds, w * 2, h * 2, dds)
            results[obj] = {"status": "ok", "kind": kind, "src": src, "png2x": png2,
                            "dds": dds if a.texconv else None, "w": w, "h": h, "alpha": has_alpha}
            n_ok += 1
            log.info("OK %s [%s %dx%d -> %dx%d] %s", obj, kind, w, h, w * 2, h * 2, msg)
        except Exception as e:  # log and keep going
            n_fail += 1
            failed.append(obj)
            results[obj] = {"status": "fail", "error": str(e)[:300]}
            log.error("HATA %s: %s\n%s", obj, e, traceback.format_exc())
            if "OutOfMemory" in type(e).__name__ and not a.no_ai:
                up.torch.cuda.empty_cache()

        elapsed = time.time() - t0
        frac = work_px_done / work_px_total
        eta = elapsed / frac * (1 - frac) if frac > 0 and n_ok else 0
        print("\r[%d/%d] %%%d | gecen %s | kalan ~%s | %-40.40s" % (
            i, total, int(frac * 100), fmt_time(elapsed), fmt_time(eta), obj.split(".")[-1]),
            end="", flush=True)
        if i % 20 == 0:
            save_results()

    save_results()
    with open(os.path.join(a.work, "failed.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(failed))
    print()
    say("Bitti: %d yeni, %d onceden hazir, %d atlandi, %d hata. Sure: %s" % (
        n_ok, n_done_before, n_skip, n_fail, fmt_time(time.time() - t0)))
    if n_fail:
        say("Hatalar icin: %s" % os.path.join(a.work, "upscale.log"))
    return 0 if (n_ok + n_done_before) > 0 or total == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
