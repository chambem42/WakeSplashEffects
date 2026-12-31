"""Two runs of the LookTests side by side, for a person to judge.

    python tools/look-compare.py BEFORE AFTER OUT_DIR [--labels "0.1.1,this branch"] [--flag 25]
        [--markdown FILE --url URL [--heading TEXT]] [--changed FILE] [--shots]
    python tools/look-compare.py --collect RUN OUT_DIR [--shots]

BEFORE and AFTER are KspTest results folders (or any folder holding the tests' Look/look-*.csv and screenshots, or one
--collect wrote; every look test's metrics merged, their names their own). Writes OUT_DIR/index.html: every metric of both runs, its change and its band (marked: changed by over
--flag percent and over its tolerance, half its band; or out of its band; one without a band, which the tests don't
check, never), then the test's clips (animations) and pictures
(particles, the wave sim's height, the foam map) before and after; with --shots its screenshots too (left out else:
the clips show the same moments, cropped, in a tenth of the bytes). The pictures and each run's look.csv are copied
into OUT_DIR (before/, after/: each as --collect writes it), so the folder can be sent as it is. With
--markdown, the same for a pull request's comment, in a <details> block titled --heading: the pictures linked as
URL/before/..., URL/after/... (where OUT_DIR is served). --changed writes the marked metrics' names. Exits 1, writing
nothing, when AFTER has no look.csv.

--collect copies one run's metrics (merged into look.csv) and pictures into OUT_DIR, flat: as CI keeps the reference pictures
(KspTests/WakeSplashEffects.KspTests/look-reference/LEG).

With Pillow, the clips are made animated WebP (timed as the test took them; --gif: GIFs, ten times the bytes) and
the screenshots copied as JPEG;
without it, standard library only, and no clips.
"""

import argparse
import csv
import html
import os
import re
import shutil
import sys
import urllib.parse

PIC_EXT = (".png", ".jpg", ".gif", ".webp")
# the clips' format: "webp" (default) or "gif" (--gif)
ANIM = "webp"


def find_look(root):
    """The run's metrics files (each look test's Look/look-NAME.csv; look.csv) and its pictures: {key: path}, keys
    vid/NAME (Look/clip-NAME/, a folder of frames), look/NAME (Look/*.png) and shot/NAME (the tests' screenshots), NAME
    without its extension; also a folder --collect wrote (look.csv, vid_NAME.webp, look_NAME.png, shot_NAME.jpg)."""
    csv_paths = []
    pics = {}
    for dirpath, _dirs, files in os.walk(root):
        parent = os.path.basename(dirpath)
        grand = os.path.basename(os.path.dirname(dirpath))
        if grand == "Look" and parent.startswith("clip-"):
            pics.setdefault("vid/" + parent[5:], dirpath)
            continue
        for f in sorted(files):
            p = os.path.join(dirpath, f)
            stem, ext = os.path.splitext(f)
            if re.match(r"^look(-[A-Za-z0-9_]+)?\.csv$", f):
                csv_paths.append(p)
            elif ext.lower() in PIC_EXT:
                if os.path.samefile(dirpath, root) and re.match(r"^(vid|look|shot)_", f):
                    kind, name = stem.split("_", 1)
                    pics.setdefault(kind + "/" + name, p)
                elif parent == "Look":
                    pics.setdefault("look/" + stem, p)
                elif grand == "screenshots":
                    # (NN-name.png, the counter dropped so runs with a different shot count still match)
                    pics.setdefault("shot/" + re.sub(r"^\d+-", "", stem), p)
    return sorted(csv_paths), pics


def num(s):
    try:
        return float(s)
    except (TypeError, ValueError):
        return None


def read_rows(paths):
    """Every metrics row of the files, in order (a metric in two files: the first)."""
    seen, out = set(), []
    for path in paths or []:
        with open(path, newline="") as fh:
            for r in csv.DictReader(fh):
                if r.get("metric") and r["metric"] not in seen:
                    seen.add(r["metric"])
                    out.append(r)
    return out


def read_metrics(paths):
    rows = {}
    order = []
    for r in read_rows(paths):
        v = num(r.get("value"))
        if v is None:
            continue
        rows[r["metric"]] = (v, num(r.get("low")), num(r.get("high")))
        order.append(r["metric"])
    return rows, order


def write_merged(paths, dst):
    """The files' rows as one look.csv."""
    with open(dst, "w", newline="") as fh:
        w = csv.DictWriter(fh, fieldnames=["metric", "value", "low", "high", "ok"], extrasaction="ignore", lineterminator="\n")
        w.writeheader()
        w.writerows(read_rows(paths))


def fmt(v):
    if v is None:
        return "-"
    if v == 0 or abs(v) >= 100:
        return f"{v:.0f}"
    return f"{v:.3g}"


def safe(name):
    """A file name from a picture's key: letters, digits, . _ - only (the runs' file names are not trusted)."""
    return re.sub(r"[^A-Za-z0-9._-]", "_", name)


try:
    from PIL import Image
except ImportError:
    Image = None


def animate(frames_dir, dst, max_frames=200):
    """A clip's frames (its *.jpg, in name order) as a looping animation (ANIM), at the interval its clip.txt gives
    (default 1/3 s)."""
    frame_ms = 333
    try:
        with open(os.path.join(frames_dir, "clip.txt")) as fh:
            m = re.search(r"interval\s*=\s*([0-9.]+)", fh.read())
            if m:
                frame_ms = max(20, round(1000 * float(m.group(1))))
    except (OSError, ValueError):
        pass
    names = sorted(f for f in os.listdir(frames_dir) if f.lower().endswith(".jpg"))[:max_frames]
    if not names:
        return False
    frames = []
    for f in names:
        with Image.open(os.path.join(frames_dir, f)) as im:
            frames.append(im.convert("RGB"))
    if ANIM == "gif":
        frames = [im.quantize(colors=128, method=Image.Quantize.MEDIANCUT) for im in frames]
        frames[0].save(dst, "GIF", save_all=True, append_images=frames[1:], duration=frame_ms, loop=0, optimize=True)
    else:
        frames[0].save(dst, "WEBP", save_all=True, append_images=frames[1:], duration=frame_ms, loop=0, quality=80, method=4)
    return True


def copy(src, out, rel_dir, key):
    """The picture copied to out/rel_dir/<key as a name>: a clip's frames as an animation, screenshots as JPEG (Pillow's; a clip
    left out without it). Its path from out, None when not copied."""
    if src is None:
        return None
    name = safe(key.replace("/", "_"))
    if os.path.isdir(src):
        if Image is None:
            return None
        rel = os.path.join(rel_dir, name + "." + ANIM)
        os.makedirs(os.path.join(out, rel_dir), exist_ok=True)
        return rel.replace(os.sep, "/") if animate(src, os.path.join(out, rel)) else None
    ext = os.path.splitext(src)[1].lower()
    jpeg = key.startswith("shot/") and ext == ".png" and Image is not None
    rel = os.path.join(rel_dir, name + (".jpg" if jpeg else ext))
    dst = os.path.join(out, rel)
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    if jpeg:
        with Image.open(src) as im:
            im.convert("RGB").save(dst, "JPEG", quality=85)
    else:
        shutil.copyfile(src, dst)
    return rel.replace(os.sep, "/")


def collect(run, out, shots):
    c, pics = find_look(run)
    if not shots:
        pics = {k: p for k, p in pics.items() if not k.startswith("shot/")}
    if not c:
        print(f"no look.csv under {run}", file=sys.stderr)
        return 1
    os.makedirs(out, exist_ok=True)
    write_merged(c, os.path.join(out, "look.csv"))
    n = sum(copy(p, out, ".", k) is not None for k, p in pics.items())
    print(f"{out}: look.csv and {n} pictures")
    return 0


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("before", help="the run before (with --collect: the run to keep)")
    ap.add_argument("after", help="the run after (with --collect: where it goes)")
    ap.add_argument("out", nargs="?")
    ap.add_argument("--labels", default="before,after")
    ap.add_argument("--flag", type=float, default=25.0, help="percent change to mark")
    ap.add_argument("--collect", action="store_true", help="copy one run's look.csv and pictures (RUN OUT_DIR)")
    ap.add_argument("--markdown", help="also write a pull request comment's block to this file")
    ap.add_argument("--url", help="where OUT_DIR is served, for --markdown's pictures")
    ap.add_argument("--heading", default="", help="--markdown's block's title")
    ap.add_argument("--changed", help="write the changed metrics' names to this file, one a line")
    ap.add_argument("--shots", action="store_true", help="the screenshots too")
    ap.add_argument("--gif", action="store_true", help="the clips as GIFs rather than animated WebP")
    a = ap.parse_args()
    global ANIM
    ANIM = "gif" if a.gif else "webp"
    if a.collect:
        return collect(a.before, a.after, a.shots)
    if a.out is None:
        ap.error("OUT_DIR is needed")
    if a.markdown and not a.url:
        ap.error("--markdown needs --url")
    labels = [s.strip() for s in a.labels.split(",")][:2]
    if len(labels) < 2:
        labels = ["before", "after"]

    runs = []
    for root in (a.before, a.after):
        c = []
        pics = {}
        if os.path.isdir(root):
            c, pics = find_look(root)
            if not a.shots:
                pics = {k: p for k, p in pics.items() if not k.startswith("shot/")}
        if not c:
            print(f"no look.csv under {root}", file=sys.stderr)
        runs.append((read_metrics(c), pics, c))
    if not runs[1][2]:
        return 1
    (m0, order0), pics0, _ = runs[0]
    (m1, order1), pics1, _ = runs[1]
    order = order0 + [k for k in order1 if k not in m0]

    os.makedirs(a.out, exist_ok=True)
    changed = []
    rows = []
    for k in order:
        v0 = m0.get(k, (None, None, None))[0]
        v1, lo, hi = m1.get(k, (None, None, None))
        change = ""
        mark = False
        # (changed: by over --flag percent and over the band's half width, the metric's tolerance, which the test's
        # baseline sets from its run-to-run spread: a noisy metric's ordinary swing is no change. One without a band
        # the tests don't check, as too noisy to (a sim's peak swings 40% between runs of the same code): shown, never
        # marked)
        banded = lo is not None and hi is not None
        tol = (hi - lo) / 2 if banded else 0
        if v0 is not None and v1 is not None and not banded:
            change = f"{100.0 * (v1 - v0) / abs(v0):+.0f}%" if v0 != 0 else "new" if v1 != 0 else ""
        elif v0 is not None and v1 is not None:
            if v0 != 0:
                pct = 100.0 * (v1 - v0) / abs(v0)
                change = f"{pct:+.0f}%"
                mark = abs(pct) > a.flag and abs(v1 - v0) > tol
            elif v1 != 0:
                change = "new"
                mark = abs(v1) > tol
        else:
            change = "only one run"
            mark = True
        band = f"{fmt(lo)} to {fmt(hi)}" if lo is not None and hi is not None else ""
        out_band = v1 is not None and lo is not None and hi is not None and not (lo <= v1 <= hi)
        if mark or out_band:
            changed.append(k)
        rows.append((k, v0, v1, change, band, "bad" if out_band else "flag" if mark else ""))

    for side, root, c in (("before", a.before, runs[0][2]), ("after", a.after, runs[1][2])):
        if c:
            os.makedirs(os.path.join(a.out, side), exist_ok=True)
            write_merged(c, os.path.join(a.out, side, "look.csv"))
    pics = []
    order_key = lambda n: ({"vid": 0, "shot": 1}.get(n.split("/", 1)[0], 2), n)
    for n in sorted(set(pics0) | set(pics1), key=order_key):
        pics.append((n.split("/", 1)[1], copy(pics0.get(n), a.out, "before", n), copy(pics1.get(n), a.out, "after", n)))

    summary = (f"{len(changed)} of {len(order)} metrics changed (by over {a.flag:.0f}% and over their tolerance) "
               f"or out of their band; those without a band, not checked, not counted")
    write_html(a, labels, summary, rows, pics)
    if a.markdown:
        write_markdown(a, labels, summary, rows, pics)
    if a.changed:
        with open(a.changed, "w", encoding="utf-8") as fh:
            fh.write("".join(k + "\n" for k in changed))
    print(f"{os.path.join(a.out, 'index.html')}: {len(order)} metrics, {len(changed)} changed, {len(pics)} pictures")
    return 0


def write_html(a, labels, summary, rows, pics):
    trs = "".join(
        f"<tr{f' class={cls}' if cls else ''}><td>{html.escape(k)}</td><td>{fmt(v0)}</td><td>{fmt(v1)}</td>"
        f"<td>{change}</td><td>{band}</td></tr>"
        for k, v0, v1, change, band, cls in rows)
    cell = lambda p: f'<a href="{html.escape(p)}"><img src="{html.escape(p)}"></a>' if p else "<i>none</i>"
    divs = "".join(f"<h3>{html.escape(n)}</h3><div class=\"pair\"><div>{cell(b)}</div><div>{cell(f)}</div></div>"
                   for n, b, f in pics)
    page = f"""<!DOCTYPE html>
<html><head><meta charset="utf-8"><title>Look: {html.escape(labels[0])} vs {html.escape(labels[1])}</title>
<style>
body {{ font-family: system-ui, sans-serif; margin: 1.5em; background: #fafafa; color: #222; }}
table {{ border-collapse: collapse; font-size: 14px; }}
td, th {{ padding: 3px 10px; border-bottom: 1px solid #ddd; text-align: right; }}
td:first-child, th:first-child {{ text-align: left; }}
tr.flag td {{ background: #fff3cd; }}
tr.bad td {{ background: #f8d7da; }}
.pair {{ display: grid; grid-template-columns: 1fr 1fr; gap: 8px; }}
.pair img {{ width: 100%; image-rendering: pixelated; border: 1px solid #ccc; }}
.heads {{ display: grid; grid-template-columns: 1fr 1fr; gap: 8px; font-weight: 600; position: sticky; top: 0; background: #fafafa; padding: 4px 0; }}
</style></head><body>
<h1>Look: {html.escape(labels[0])} vs {html.escape(labels[1])}</h1>
<p>{summary} (yellow: changed; red: out of band).</p>
<table><tr><th>metric</th><th>{html.escape(labels[0])}</th><th>{html.escape(labels[1])}</th><th>change</th><th>band</th></tr>
{trs}
</table>
<h2>Pictures</h2>
<div class="heads"><div>{html.escape(labels[0])}</div><div>{html.escape(labels[1])}</div></div>
{divs}
</body></html>
"""
    with open(os.path.join(a.out, "index.html"), "w", encoding="utf-8") as fh:
        fh.write(page)


def md(s):
    """Text from the runs, safe in a markdown table cell."""
    return html.escape(s).replace("|", "&#124;")


def write_markdown(a, labels, summary, rows, pics):
    base = a.url.rstrip("/")
    img = lambda p: f'<img src="{html.escape(base + "/" + urllib.parse.quote(p))}" width="100%">' if p else "<i>none</i>"
    head = f"| metric | {md(labels[0])} | {md(labels[1])} | change | band |\n|---|--:|--:|--:|--:|\n"
    line = lambda r: f"| {'**' if r[5] else ''}{md(r[0])}{'**' if r[5] else ''} | {fmt(r[1])} | {fmt(r[2])} | {r[3]} | {r[4]} |\n"
    marked = [r for r in rows if r[5]]
    out = [f"<details><summary><b>{md(a.heading)}</b>: {summary}</summary>\n\n"]
    if marked:
        out.append(head + "".join(line(r) for r in marked) + "\n")
    out.append("<details><summary>All metrics</summary>\n\n" + head + "".join(line(r) for r in rows) + "\n</details>\n\n")
    out.append(f"<table><tr><th>{md(labels[0])}</th><th>{md(labels[1])}</th></tr>\n")
    for n, b, f in pics:
        out.append(f'<tr><td colspan="2" align="center"><b>{md(n)}</b></td></tr>\n<tr><td>{img(b)}</td><td>{img(f)}</td></tr>\n')
    out.append("</table>\n\n</details>\n")
    with open(a.markdown, "w", encoding="utf-8") as fh:
        fh.write("".join(out))


if __name__ == "__main__":
    sys.exit(main())
