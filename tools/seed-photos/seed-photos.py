#!/usr/bin/env python3
"""
seed-photos — a library of sample photos for building the Photos app.

Makes a few hundred pictures (city, sea, snow, sunsets, forest, night, a dog,
a café table …) with the metadata a camera writes — the date taken with its offset, make and
model, GPS, an orientation — plus videos, Live Photos (a still and a short
movie of the same name) and edits (<name>_edited.jpg), spread over the years
in trips and everyday days. Every picture says its number, date and place,
so the timeline's order can be checked by eye.

The pictures come from base photos in --bases (default
~/.cache/fishbowl-seed-photos/, files named <scene>-<n>.jpg — scenes city,
sea, snow, sunset, forest, night, home, food; generated once, e.g. with Grok),
each one a different crop, mirrored, its light and colour moved a little;
videos and Live Photos are slow pans over one. Without bases it draws simple
scenes itself.

They go through the running host's Files API into the workspace's
Photos/Beispiele/<year>/<month>/ — the indexer finds them and makes the
previews in the background, like any upload. --remove trashes that folder.

    tools/seed-photos/seed-photos.py                    # personal workspace
    tools/seed-photos/seed-photos.py --space familie    # a space
    tools/seed-photos/seed-photos.py --count 120        # fewer (default 600)
    tools/seed-photos/seed-photos.py --remove           # to the trash

The key: --token, else $FISHBOWL_TOKEN, else the one in the repo's
.mcp.json. It needs write:files in that workspace. Needs Pillow and numpy;
videos need ffmpeg (left out without it).
"""

import argparse
import concurrent.futures as cf
import datetime as dt
import json
import math
import os
import random
import shutil
import subprocess
import sys
import tempfile
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

try:
    import numpy as np
    from PIL import Image, ImageDraw, ImageFilter, ImageFont, ExifTags
except ImportError:
    sys.exit("seed-photos needs Pillow and numpy (pip install pillow numpy)")

ROOT = "Photos/Beispiele"

# name, latitude, longitude, UTC offset in summer / winter
PLACES = {
    "Hamburg": (53.5511, 9.9937, 2, 1),
    "Lissabon": (38.7223, -9.1393, 1, 0),
    "Paris": (48.8566, 2.3522, 2, 1),
    "Rom": (41.9028, 12.4964, 2, 1),
    "Kopenhagen": (55.6761, 12.5683, 2, 1),
    "Garmisch": (47.4917, 11.0955, 2, 1),
    "Rügen": (54.4155, 13.4337, 2, 1),
    "Barcelona": (41.3874, 2.1686, 2, 1),
    "Edinburgh": (55.9533, -3.1883, 1, 0),
    "Kreta": (35.2401, 24.8093, 3, 2),
}

# A trip: place, first day, days, photos a day, the scenes it shows.
TRIPS = [
    ("Lissabon", "2019-07-12", 6, 9, ["city", "sea", "sunset", "food"]),
    ("Garmisch", "2020-02-08", 5, 7, ["snow", "mountains"]),
    ("Rügen", "2021-08-02", 8, 6, ["sea", "forest", "sunset", "home"]),
    ("Paris", "2022-04-15", 4, 10, ["city", "night", "food"]),
    ("Kreta", "2023-06-20", 9, 8, ["sea", "mountains", "sunset"]),
    ("Kopenhagen", "2024-05-09", 4, 8, ["city", "sea", "food"]),
    ("Edinburgh", "2024-10-03", 5, 7, ["city", "night", "forest"]),
    ("Barcelona", "2025-09-12", 6, 9, ["city", "sea", "night", "food"]),
    ("Garmisch", "2026-01-03", 4, 6, ["snow", "mountains"]),
]

CAMERAS = [
    ("Apple", "iPhone 11"),
    ("Apple", "iPhone 13 Pro"),
    ("Apple", "iPhone 15 Pro"),
    ("Canon", "EOS R6"),
    ("SONY", "ILCE-7M3"),
    ("FUJIFILM", "X100V"),
]

SKIES = {
    "day": [((90, 150, 220), (190, 220, 245))],
    "sunset": [((60, 40, 110), (250, 150, 80)), ((30, 50, 110), (245, 120, 90))],
    "night": [((8, 12, 35), (40, 50, 95))],
    "snow": [((150, 185, 225), (230, 238, 248))],
}


def summer(d):
    # Close enough for sample data: CEST from the last Sunday of March to October.
    return 4 <= d.month <= 9 or (d.month == 3 and d.day >= 28) or (d.month == 10 and d.day < 26)


def gradient(w, h, top, bottom):
    t = np.linspace(0, 1, h)[:, None, None]
    a = np.array(top, dtype=float)[None, None, :]
    b = np.array(bottom, dtype=float)[None, None, :]
    rows = a + (b - a) * t
    return Image.fromarray(np.repeat(rows, w, axis=1).astype("uint8"), "RGB")


def ridge(rng, w, base, rough, steps=40):
    pts, y = [], base + rng.uniform(-rough, rough)
    for i in range(steps + 1):
        y += rng.uniform(-rough, rough) * 0.5
        y = max(base - rough * 2, min(base + rough, y))
        pts.append((w * i / steps, y))
    return pts


def draw_scene(rng, w, h, kind):
    sky = "sunset" if kind == "sunset" else "night" if kind == "night" else "snow" if kind == "snow" else "day"
    top, bottom = rng.choice(SKIES[sky])
    img = gradient(w, h, top, bottom)
    d = ImageDraw.Draw(img, "RGBA")
    horizon = h * rng.uniform(0.5, 0.68)

    # the sun or the moon, with a glow
    if kind in ("sunset", "night", "sea", "mountains", "snow") and rng.random() < 0.85:
        glow = Image.new("RGBA", (w, h), (0, 0, 0, 0))
        g = ImageDraw.Draw(glow)
        r = h * (0.05 if kind != "night" else 0.035)
        cx, cy = w * rng.uniform(0.2, 0.8), horizon - h * rng.uniform(0.08, 0.3)
        col = (255, 225, 150) if kind == "sunset" else (240, 240, 225) if kind == "night" else (255, 250, 220)
        g.ellipse((cx - r * 3, cy - r * 3, cx + r * 3, cy + r * 3), fill=col + (60,))
        glow = glow.filter(ImageFilter.GaussianBlur(r))
        img.paste(glow, (0, 0), glow)
        d.ellipse((cx - r, cy - r, cx + r, cy + r), fill=col + (255,))

    if kind == "night":
        for _ in range(140):
            x, y = rng.uniform(0, w), rng.uniform(0, horizon)
            d.point((x, y), fill=(255, 255, 255, rng.randint(80, 255)))

    if kind in ("mountains", "snow"):
        for layer in range(3):
            base = horizon - h * (0.18 - layer * 0.07)
            pts = ridge(rng, w, base, h * 0.09)
            shade = 90 + layer * 40 if kind == "snow" else 60 + layer * 25
            col = (shade, shade + 10, shade + 30) if kind == "snow" else (shade - 20, shade, shade - 10)
            d.polygon(pts + [(w, h), (0, h)], fill=col + (255,))
            if kind == "snow":
                cap = [(x, y) for x, y in pts]
                d.line(cap, fill=(250, 250, 255, 220), width=max(2, h // 120))
        if kind == "snow":
            d.rectangle((0, horizon + h * 0.05, w, h), fill=(236, 240, 247, 255))

    if kind in ("sea", "sunset"):
        sea = gradient(w, int(h - horizon), (30, 80, 120) if kind == "sea" else (70, 50, 90), (10, 40, 70))
        img.paste(sea, (0, int(horizon)))
        for _ in range(60):
            y = rng.uniform(horizon + 4, h)
            x = rng.uniform(0, w)
            ln = rng.uniform(w * 0.02, w * 0.08)
            d.line((x, y, x + ln, y), fill=(255, 255, 255, rng.randint(25, 90)), width=2)
        if rng.random() < 0.5:
            d.polygon([(0, h), (0, h * 0.85), (w * 0.4, h * 0.92), (w * 0.6, h)], fill=(214, 190, 150, 255))

    if kind in ("city", "night"):
        x = 0
        while x < w:
            bw = rng.uniform(w * 0.04, w * 0.11)
            bh = rng.uniform(h * 0.15, h * 0.5)
            top_y = horizon + h * 0.12 - bh
            col = (40, 45, 60) if kind == "night" else tuple(rng.randint(120, 200) for _ in range(3))
            d.rectangle((x, top_y, x + bw, h), fill=col + (255,))
            for wy in np.arange(top_y + 10, h - 10, max(14, h // 40)):
                for wx in np.arange(x + 6, x + bw - 8, max(12, w // 80)):
                    lit = rng.random() < (0.45 if kind == "night" else 0.15)
                    wc = (255, 220, 140, 230) if lit else (30, 40, 60, 160)
                    d.rectangle((wx, wy, wx + 5, wy + 7), fill=wc)
            x += bw + rng.uniform(0, w * 0.01)
        d.rectangle((0, horizon + h * 0.12, w, h), fill=(60, 60, 66, 255))

    if kind == "forest":
        d.rectangle((0, horizon, w, h), fill=(50, 90, 50, 255))
        for _ in range(70):
            x = rng.uniform(-20, w + 20)
            th = rng.uniform(h * 0.12, h * 0.35)
            y = rng.uniform(horizon - h * 0.02, h * 0.95)
            tw = th * 0.35
            g = rng.randint(50, 100)
            d.polygon([(x, y - th), (x - tw, y), (x + tw, y)], fill=(20, g, 35, 255))

    return img


# A trip's scene → the base photos that show it.
BASE_OF = {"mountains": "snow"}
BASES = {}


def load_bases(folder):
    if not folder or not Path(folder).is_dir():
        return
    for f in sorted(Path(folder).glob("*.jpg")):
        BASES.setdefault(f.stem.rsplit("-", 1)[0], []).append(f)


def from_base(rng, scene, w, h):
    """A different picture from one base photo: a crop of the shape asked
    for, maybe mirrored, its light and colour moved a little."""
    pool = BASES.get(BASE_OF.get(scene, scene)) or BASES.get("home")
    if not pool:
        return None
    src = Image.open(rng.choice(pool)).convert("RGB")
    sw, sh = src.size
    aim = w / h
    cw, ch = (sw, sw / aim) if sw / sh < aim else (sh * aim, sh)
    zoom = rng.uniform(0.62, 1.0)
    cw, ch = cw * zoom, ch * zoom
    x, y = rng.uniform(0, sw - cw), rng.uniform(0, sh - ch)
    img = src.crop((int(x), int(y), int(x + cw), int(y + ch))).resize((w, h), Image.Resampling.LANCZOS)
    if rng.random() < 0.5:
        img = img.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
    a = np.asarray(img).astype(float)
    a = a * rng.uniform(0.82, 1.12)                                     # exposure
    a = (a - 128) * rng.uniform(0.9, 1.12) + 128                         # contrast
    a = a * np.array([rng.uniform(0.94, 1.06), 1.0, rng.uniform(0.94, 1.06)])  # warm / cool
    grey = a.mean(axis=2, keepdims=True)
    a = grey + (a - grey) * rng.uniform(0.85, 1.2)                       # saturation
    return Image.fromarray(np.clip(a, 0, 255).astype("uint8"), "RGB")


def caption(img, lines):
    d = ImageDraw.Draw(img, "RGBA")
    size = max(14, min(img.width, img.height) // 40)
    try:
        font = ImageFont.truetype("DejaVuSans.ttf", size)
    except OSError:
        font = ImageFont.load_default(size=size)
    pad = size // 2
    text = "\n".join(lines)
    box = d.multiline_textbbox((0, 0), text, font=font, spacing=size // 4)
    bw, bh = box[2] - box[0], box[3] - box[1]
    x, y = pad * 2, img.height - bh - pad * 4
    d.rounded_rectangle((x - pad, y - pad, x + bw + pad, y + bh + pad * 1.6), radius=pad, fill=(0, 0, 0, 90))
    d.multiline_text((x, y), text, font=font, fill=(255, 255, 255, 235), spacing=size // 4)


def grain(img, rng):
    a = np.asarray(img).astype(np.int16)
    noise = np.random.default_rng(rng.randint(0, 2**31)).normal(0, 5, a.shape[:2])[..., None]
    return Image.fromarray(np.clip(a + noise, 0, 255).astype("uint8"), "RGB")


def dms(value):
    value = abs(value)
    deg = int(value)
    minutes = int((value - deg) * 60)
    seconds = round(((value - deg) * 60 - minutes) * 60, 2)
    return (float(deg), float(minutes), float(seconds))


def exif_for(item, orientation=1):
    exif = Image.Exif()
    taken = item["taken"].strftime("%Y:%m:%d %H:%M:%S")
    exif[ExifTags.Base.Make] = item["make"]
    exif[ExifTags.Base.Model] = item["model"]
    exif[ExifTags.Base.DateTime] = taken
    exif[ExifTags.Base.Orientation] = orientation
    sub = exif.get_ifd(ExifTags.IFD.Exif)
    sub[ExifTags.Base.DateTimeOriginal] = taken
    sub[ExifTags.Base.DateTimeDigitized] = taken
    if item["offset"] is not None:
        off = f"{'+' if item['offset'] >= 0 else '-'}{abs(item['offset']):02d}:00"
        sub[ExifTags.Base.OffsetTimeOriginal] = off
        sub[ExifTags.Base.OffsetTime] = off
    if item["gps"]:
        lat, lon = item["gps"]
        gps = exif.get_ifd(ExifTags.IFD.GPSInfo)
        gps[ExifTags.GPS.GPSLatitudeRef] = "N" if lat >= 0 else "S"
        gps[ExifTags.GPS.GPSLatitude] = dms(lat)
        gps[ExifTags.GPS.GPSLongitudeRef] = "E" if lon >= 0 else "W"
        gps[ExifTags.GPS.GPSLongitude] = dms(lon)
    return exif


def plan(count, rng):
    """The library: trips first, then everyday days at home to fill up."""
    trips = []
    for place, first, days, per_day, scenes in TRIPS:
        start = dt.date.fromisoformat(first)
        for day in range(days):
            for _ in range(rng.randint(max(1, per_day - 3), per_day + 2)):
                trips.append(dict(place=place, date=start + dt.timedelta(days=day), scene=rng.choice(scenes)))
    # Trips are at most a little over half; everyday days at home fill the rest,
    # so most months of the years have something.
    rng.shuffle(trips)
    items = trips[:int(count * 0.55)]
    home_scenes = ["home", "home", "food", "forest", "city", "sunset"]
    first, last = dt.date(2018, 3, 1), dt.date(2026, 1, 25)
    while len(items) < count:
        day = first + dt.timedelta(days=rng.randint(0, (last - first).days))
        for _ in range(min(rng.randint(1, 4), count - len(items))):
            items.append(dict(place="Hamburg", date=day, scene=rng.choice(home_scenes)))
    items = sorted(items, key=lambda i: i["date"])
    for i, it in enumerate(items):
        hour = 20 + rng.random() * 2 if it["scene"] in ("night",) else 18 + rng.random() * 2 if it["scene"] == "sunset" else 8 + rng.random() * 9
        lat, lon, s_off, w_off = PLACES[it["place"]]
        off = s_off if summer(it["date"]) else w_off
        it["taken"] = dt.datetime.combine(it["date"], dt.time()) + dt.timedelta(hours=hour)
        it["offset"] = None if rng.random() < 0.08 else off   # an old camera writes no offset
        it["gps"] = None if rng.random() < 0.12 else (lat + rng.uniform(-0.02, 0.02), lon + rng.uniform(-0.02, 0.02))
        it["make"], it["model"] = rng.choice(CAMERAS if it["date"].year >= 2021 else CAMERAS[:1] + CAMERAS[3:])
        it["shape"] = rng.choices(["landscape", "portrait", "square", "pano"], [62, 28, 6, 4])[0]
        it["no"] = i + 1
    return items


SIZES = {"landscape": (1600, 1200), "portrait": (1200, 1600), "square": (1400, 1400), "pano": (2400, 800)}


def render(item, out_dir, rng, kind=None):
    w, h = SIZES[item["shape"]]
    scene = kind or item["scene"]
    img = from_base(rng, scene, w, h)
    img = grain(img if img is not None else draw_scene(rng, w, h, "city" if scene in ("home", "food") else scene), rng)
    when = item["taken"].strftime("%d.%m.%Y %H:%M")
    caption(img, [f"Beispiel #{item['no']:03d}", f"{when} · {item['place']}"])
    return img


def ffmpeg_video(path, seconds, w, h, taken_utc, seed, still=None):
    """A video: a slow pan into `still` (a picture of the same scene), else
    moving colour."""
    stamp = ["-metadata", f"creation_time={taken_utc.strftime('%Y-%m-%dT%H:%M:%S.000000Z')}"]
    out = ["-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "27", *stamp, "-movflags", "+faststart", str(path)]
    if still is not None:
        frame = path.with_suffix(".frame.jpg")
        still.resize((w * 2, h * 2), Image.Resampling.BICUBIC).save(frame, "JPEG", quality=90)
        frames = int(seconds * 30)
        pan = (f"zoompan=z='1+0.18*on/{frames}':x='iw/2-(iw/zoom/2)+on*0.4':y='ih/2-(ih/zoom/2)':"
               f"d={frames}:s={w}x{h}:fps=30")
        cmd = ["ffmpeg", "-loglevel", "error", "-y", "-loop", "1", "-i", str(frame), "-vf", pan, "-t", str(seconds), *out]
        try:
            subprocess.run(cmd, check=True)
        finally:
            frame.unlink(missing_ok=True)
        return
    src = f"gradients=s={w}x{h}:speed=0.015:seed={seed}:n=4"
    cmd = ["ffmpeg", "-loglevel", "error", "-y", "-f", "lavfi", "-i", src, "-t", str(seconds), "-vf", "noise=alls=8:allf=t", *out]
    subprocess.run(cmd, check=True)


def build(count, seed, work):
    rng = random.Random(seed)
    items = plan(count, rng)
    files = []   # (local path, remote path)
    has_ffmpeg = shutil.which("ffmpeg") is not None
    picks = list(range(len(items)))
    rng.shuffle(picks)
    live = set(picks[:10])
    videos = set(picks[10:22]) if has_ffmpeg else set()
    edited = set(picks[22:28])
    pngs = set(picks[28:32])
    turned = set(picks[32:37])
    favourite_hint = []

    for idx, it in enumerate(items):
        folder = f"{ROOT}/{it['taken']:%Y}/{it['taken']:%m}"
        name = f"IMG_{1000 + it['no']:04d}"
        local_dir = work / folder
        local_dir.mkdir(parents=True, exist_ok=True)
        utc = it["taken"] - dt.timedelta(hours=it["offset"] if it["offset"] is not None else 1)

        if idx in videos:
            w, h = (1280, 720) if it["shape"] != "portrait" else (720, 1280)
            p = local_dir / f"{name}.MOV"
            ffmpeg_video(p, rng.choice([6, 9, 14, 23, 41]), w, h, utc, rng.randint(1, 10_000),
                         from_base(rng, it["scene"], w, h))
            files.append((p, f"{folder}/{p.name}"))
            continue

        if idx in pngs:
            # a screenshot: no camera, no metadata at all
            img = render(dict(it, shape="portrait"), local_dir, rng, kind="city")
            p = local_dir / f"Bildschirmfoto {it['taken']:%Y-%m-%d} um {it['taken']:%H.%M.%S}.png"
            img.save(p, "PNG", optimize=False)
            os.utime(p, (utc.timestamp(), utc.timestamp()))
            files.append((p, f"{folder}/{p.name}"))
            continue

        img = render(it, local_dir, rng)
        upright = img
        orientation = 1
        if idx in turned:
            # stored sideways, upright only when the orientation is honoured
            img = img.transpose(Image.Transpose.ROTATE_90)
            orientation = 6
        p = local_dir / f"{name}.JPG"
        img.save(p, "JPEG", quality=84, exif=exif_for(it, orientation))
        files.append((p, f"{folder}/{p.name}"))

        if idx in edited:
            look = np.asarray(img.convert("L").convert("RGB")).astype(float)
            warm = np.clip(look * [1.08, 0.98, 0.85], 0, 255).astype("uint8")
            e = local_dir / f"{name}_edited.jpg"
            Image.fromarray(warm, "RGB").save(e, "JPEG", quality=84, exif=exif_for(it, orientation))
            files.append((e, f"{folder}/{e.name}"))

        if idx in live and has_ffmpeg:
            w, h = (1280, 960) if it["shape"] != "portrait" else (960, 1280)
            m = local_dir / f"{name}.MOV"
            ffmpeg_video(m, 3, w, h, utc, rng.randint(1, 10_000), upright.resize((w, h)) if BASES else None)
            files.append((m, f"{folder}/{m.name}"))

    add_duplicates(items, files, work, random.Random(seed * 7919 + 1))
    return items, files


def add_duplicates(items, files, work, rng):
    """What a real library holds twice: exact copies in another folder, smaller
    copies (a shared album keeps 2048 px at most), and bursts — frames a
    moment apart. Drawn with their own random numbers, so the library around
    them stays the same for a seed."""
    jpgs = [(p, r) for p, r in files if p.suffix == ".JPG"]
    item_of = {f"IMG_{1000 + it['no']:04d}": it for it in items}
    picks = rng.sample(jpgs, min(len(jpgs), 11))
    for i, (path, remote) in enumerate(picks):
        it = item_of.get(path.stem)
        if it is None:
            continue
        if i < 4:   # the same bytes, filed twice
            folder = work / ROOT / "Kopien"
            folder.mkdir(parents=True, exist_ok=True)
            copy = folder / path.name
            shutil.copyfile(path, copy)
            files.append((copy, f"{ROOT}/Kopien/{copy.name}"))
        elif i < 8:   # a smaller copy, as a shared album keeps it
            folder = work / ROOT / "Geteilt"
            folder.mkdir(parents=True, exist_ok=True)
            img = Image.open(path)
            exif = img.getexif()
            small = img.convert("RGB")
            small.thumbnail((800, 800), Image.Resampling.LANCZOS)
            copy = folder / f"{path.stem}_geteilt.jpg"
            small.save(copy, "JPEG", quality=68, exif=exif)
            files.append((copy, f"{ROOT}/Geteilt/{copy.name}"))
        else:   # a burst: two more frames a second apart
            img = Image.open(path)
            base = img.convert("RGB")
            orientation = img.getexif().get(ExifTags.Base.Orientation, 1)
            for n in (1, 2):
                w, h = base.size
                dx, dy = rng.randint(2, 8), rng.randint(2, 8)
                frame = base.crop((dx, dy, w - (8 - dx), h - (8 - dy))).resize((w, h))
                a = np.clip(np.asarray(frame).astype(float) * rng.uniform(0.97, 1.03), 0, 255).astype("uint8")
                later = dict(it, taken=it["taken"] + dt.timedelta(seconds=n))
                copy = path.with_name(f"{path.stem}_serie{n}.JPG")
                Image.fromarray(a, "RGB").save(copy, "JPEG", quality=84, exif=exif_for(later, orientation))
                files.append((copy, remote.rsplit("/", 1)[0] + "/" + copy.name))


def api(base, space):
    return f"{base}/api/v1/spaces/{urllib.parse.quote(space)}/files" if space else f"{base}/api/v1/files"


def request(method, url, token, data=None, headers=None):
    req = urllib.request.Request(url, data=data, method=method, headers={"Authorization": f"Bearer {token}", **(headers or {})})
    with urllib.request.urlopen(req, timeout=120) as r:
        return r.status, r.read()


def upload(base, space, token, local, remote):
    url = f"{api(base, space)}/content?path={urllib.parse.quote(remote)}&parents=1"
    data = local.read_bytes()
    try:
        request("PUT", url, token, data, {
            "X-Fishbowl-Upload": "1", "If-None-Match": "*",
            "Content-Type": "application/octet-stream", "Content-Length": str(len(data)),
        })
        return "uploaded"
    except urllib.error.HTTPError as e:
        if e.code == 412:
            return "there"
        raise RuntimeError(f"{remote}: {e.code} {e.read()[:200]!r}")


def token_from_repo():
    here = Path(__file__).resolve()
    for d in here.parents:
        f = d / ".mcp.json"
        if f.exists():
            for server in json.loads(f.read_text()).get("mcpServers", {}).values():
                auth = (server.get("headers") or {}).get("Authorization", "")
                if auth.startswith("Bearer "):
                    return auth.split(" ", 1)[1]
    return None


def main():
    ap = argparse.ArgumentParser(description="Sample photos for the Photos app.")
    ap.add_argument("--url", default=os.environ.get("FISHBOWL_URL", "http://localhost:7181"))
    ap.add_argument("--token", default=os.environ.get("FISHBOWL_TOKEN"))
    ap.add_argument("--space", help="a space's slug (default: the personal workspace)")
    ap.add_argument("--count", type=int, default=600, help="pictures (default 600)")
    ap.add_argument("--seed", type=int, default=7, help="the same seed draws the same library")
    ap.add_argument("--remove", action="store_true", help=f"move {ROOT} to the trash")
    ap.add_argument("--keep", help="keep the generated files in this folder")
    ap.add_argument("--bases", default=str(Path.home() / ".cache" / "fishbowl-seed-photos"),
                    help="base photos <scene>-<n>.jpg (default ~/.cache/fishbowl-seed-photos)")
    args = ap.parse_args()
    token = args.token or token_from_repo()
    if not token:
        sys.exit("No key: pass --token, set FISHBOWL_TOKEN, or keep one in .mcp.json")

    if args.remove:
        try:
            request("DELETE", f"{api(args.url, args.space)}?path={urllib.parse.quote(ROOT)}", token)
            print(f"{ROOT} is in the trash (Files → Trash to empty it).")
        except urllib.error.HTTPError as e:
            sys.exit(f"Could not remove {ROOT}: {e.code} {e.read()[:200]!r}")
        return

    load_bases(args.bases)
    work = Path(args.keep) if args.keep else Path(tempfile.mkdtemp(prefix="fishbowl-photos-"))
    try:
        source = f"from {sum(map(len, BASES.values()))} base photos" if BASES else "drawn"
        print(f"Making {args.count} pictures ({source}) …", file=sys.stderr)
        items, files = build(args.count, args.seed, work)
        print(f"Uploading {len(files)} files to {ROOT}/ …", file=sys.stderr)
        done = {"uploaded": 0, "there": 0}
        with cf.ThreadPoolExecutor(4) as pool:
            for result in pool.map(lambda f: upload(args.url, args.space, token, *f), files):
                done[result] += 1
        years = sorted({i["taken"].year for i in items})
        print(f"{done['uploaded']} uploaded, {done['there']} already there — {years[0]}–{years[-1]}. "
              f"The previews follow in the background.")
    finally:
        if not args.keep:
            shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    main()
