"""
OMDU-HD preview: builds an HTML page with before/after pairs for ~30 sample
textures (side by side, synced scroll, zoom) and opens it in the browser.

  python preview.py --work D:\\OMDU-HD\\work [--count 30] [--no-open]
"""
import argparse
import html
import json
import os
import sys
import webbrowser
from pathlib import Path

from PIL import Image


def rel_or_uri(path, base):
    try:
        return os.path.relpath(path, base).replace(os.sep, "/")
    except ValueError:              # different drive on Windows
        return Path(path).resolve().as_uri()


def pick(items, count):
    """Mostly colour maps (largest first, spread over packages), plus a few
    normal/mask/alpha examples."""
    colour = [x for x in items if x[1]["kind"] == "color"]
    alpha = [x for x in colour if x[1].get("alpha")]
    other = [x for x in items if x[1]["kind"] != "color"]
    area = lambda x: x[1].get("w", 0) * x[1].get("h", 0)
    for lst in (colour, alpha, other):
        lst.sort(key=area, reverse=True)

    chosen, seen = [], set()

    def take(lst, n):
        # round-robin over packages so one package does not fill the page
        by_pkg = {}
        for x in lst:
            by_pkg.setdefault(x[0].split(".")[0], []).append(x)
        queues = list(by_pkg.values())
        while n > 0 and any(queues):
            for q in queues:
                while q and q[0][0] in seen:
                    q.pop(0)
                if q and n > 0:
                    x = q.pop(0)
                    chosen.append(x)
                    seen.add(x[0])
                    n -= 1

    n_other = min(len(other), max(2, count // 6))
    n_alpha = min(len(alpha), max(2, count // 6))
    take(alpha, n_alpha)
    take(other, n_other)
    take(colour, count - len(chosen))
    return chosen


PAGE = """<!DOCTYPE html>
<html lang="tr"><head><meta charset="utf-8">
<title>OMDU-HD onizleme</title>
<style>
 body{background:#16181c;color:#ddd;font:14px/1.4 Segoe UI,Arial,sans-serif;margin:0}
 header{position:sticky;top:0;background:#22252b;padding:10px 16px;z-index:9;
        display:flex;gap:12px;align-items:center;flex-wrap:wrap;border-bottom:1px solid #333}
 header b{font-size:16px}
 button{background:#333842;color:#eee;border:1px solid #555;border-radius:4px;padding:4px 10px;cursor:pointer}
 button.on{background:#3d6fd6;border-color:#3d6fd6}
 .card{margin:18px 16px;padding:10px;background:#1d2025;border-radius:6px}
 .card h3{margin:0 0 6px;font-size:14px;font-weight:600;word-break:break-all}
 .card small{color:#999}
 .pair{display:grid;grid-template-columns:1fr 1fr;gap:8px}
 .pane{height:460px;overflow:auto;background:#000;position:relative}
 .pane.chk{background:repeating-conic-gradient(#444 0 25%,#666 0 50%) 0 0/16px 16px}
 .pane img{display:block}
 .lbl{position:sticky;top:0;left:0;background:rgba(0,0,0,.65);padding:2px 8px;font-size:12px;z-index:2;width:max-content}
 .pix img.src{image-rendering:pixelated}
</style></head><body>
<header>
 <b>OMDU-HD onizleme</b>
 <span>Sol: orijinal &nbsp;|&nbsp; Sag: yeni (2x)</span>
 <span>Yakinlastir:</span>
 <span id="zooms"></span>
 <button id="pix">Orijinal: pikselli</button>
 <span style="color:#999">Kaydirma iki tarafta birlikte hareket eder. Resme tiklayinca 2x/1x arasinda gecer.</span>
</header>
__CARDS__
<script>
let zoom = 1;
const zooms = [0.5, 1, 2, 4];
const zbox = document.getElementById('zooms');
zooms.forEach(z => {
  const b = document.createElement('button');
  b.textContent = z + 'x';
  b.onclick = () => setZoom(z);
  b.dataset.z = z;
  zbox.appendChild(b);
});
function setZoom(z) {
  zoom = z;
  document.querySelectorAll('#zooms button').forEach(b => b.classList.toggle('on', +b.dataset.z === z));
  document.querySelectorAll('img[data-w]').forEach(img => {
    img.style.width = (img.dataset.w * z) + 'px';
    img.style.height = (img.dataset.h * z) + 'px';
  });
}
setZoom(1);
document.getElementById('pix').onclick = e => {
  document.body.classList.toggle('pix');
  e.target.classList.toggle('on');
};
document.querySelectorAll('.pair').forEach(pair => {
  const panes = pair.querySelectorAll('.pane');
  let lock = false;
  panes.forEach((p, i) => p.addEventListener('scroll', () => {
    if (lock) return;
    lock = true;
    const o = panes[1 - i];
    o.scrollLeft = p.scrollLeft; o.scrollTop = p.scrollTop;
    requestAnimationFrame(() => lock = false);
  }));
  pair.querySelectorAll('img').forEach(img => img.addEventListener('click', () => setZoom(zoom >= 2 ? 1 : 2)));
});
</script>
</body></html>
"""

CARD = """<div class="card">
 <h3>{title}</h3><small>{info}</small>
 <div class="pair">
  <div class="pane{chk}"><div class="lbl">Orijinal {w}x{h}</div>
   <img class="src" loading="lazy" src="{src}" data-w="{w2}" data-h="{h2}"></div>
  <div class="pane{chk}"><div class="lbl">Yeni {w2}x{h2}</div>
   <img loading="lazy" src="{new}" data-w="{w2}" data-h="{h2}"></div>
 </div>
</div>"""

KIND_TR = {"color": "renk (AI)", "normal": "normal map (Lanczos)", "mask": "maske/specular (Lanczos)"}


def main():
    ap = argparse.ArgumentParser(description="OMDU-HD once/sonra onizleme sayfasi")
    ap.add_argument("--work", required=True)
    ap.add_argument("--count", type=int, default=30)
    ap.add_argument("--out", help="HTML yolu (varsayilan: <work>/onizleme.html)")
    ap.add_argument("--no-open", action="store_true")
    a = ap.parse_args()

    with open(os.path.join(a.work, "results.json"), encoding="utf-8") as f:
        results = json.load(f)
    items = [(k, v) for k, v in results.items()
             if v.get("status") == "ok" and v.get("png2x") and os.path.exists(v["png2x"])
             and v.get("src") and os.path.exists(v["src"])]
    if not items:
        print("Onizleme icin islenmis doku bulunamadi.")
        return 1
    for k, v in items:                 # fill sizes for entries resumed from older runs
        if not v.get("w"):
            v["w"], v["h"] = Image.open(v["src"]).size
            v["alpha"] = Image.open(v["png2x"]).mode == "RGBA"

    out = a.out or os.path.join(a.work, "onizleme.html")
    base = os.path.dirname(os.path.abspath(out))
    cards = []
    for obj, v in pick(items, a.count):
        w, h = v["w"], v["h"]
        info = "%s%s" % (KIND_TR.get(v["kind"], v["kind"]), ", alfa" if v.get("alpha") else "")
        cards.append(CARD.format(
            title=html.escape(obj), info=html.escape(info), w=w, h=h, w2=w * 2, h2=h * 2,
            chk=" chk" if v.get("alpha") else "",
            src=html.escape(rel_or_uri(v["src"], base)), new=html.escape(rel_or_uri(v["png2x"], base))))
    with open(out, "w", encoding="utf-8") as f:
        f.write(PAGE.replace("__CARDS__", "\n".join(cards)))
    print("Onizleme: %s (%d doku)" % (out, len(cards)))
    if not a.no_open:
        if sys.platform == "win32":
            os.startfile(out)
        else:
            webbrowser.open(Path(out).resolve().as_uri())
    return 0


if __name__ == "__main__":
    sys.exit(main())
