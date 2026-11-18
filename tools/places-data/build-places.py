#!/usr/bin/env python3
"""
build-places — the town table the Photos app names a photo's place from.

From GeoNames (https://www.geonames.org, CC BY 4.0): every populated place
with more than 1000 people (cities1000), without sections of a city and
historical or abandoned places, each with its German name where GeoNames has
one that differs (alternateNamesV2). Written as
src/Fishbowl.Media/Places/places.tsv.gz — one place a line:

    id  latitude  longitude  country  population  name  name_de

and the countries (countryInfo.txt, with their German names) as
src/Fishbowl.Media/Places/countries.tsv:

    iso  name  names_de   (every German name, "|" between them)

The downloads stay in ~/.cache/geonames (cities1000.zip ~11 MB,
alternateNamesV2.zip ~205 MB); run again to refresh them:

    curl -o ~/.cache/geonames/cities1000.zip https://download.geonames.org/export/dump/cities1000.zip
    curl -o ~/.cache/geonames/alternateNamesV2.zip https://download.geonames.org/export/dump/alternateNamesV2.zip
    tools/places-data/build-places.py
"""

import gzip
import io
import sys
import zipfile
from pathlib import Path

CACHE = Path.home() / ".cache" / "geonames"
OUT = Path(__file__).resolve().parents[2] / "src" / "Fishbowl.Media" / "Places" / "places.tsv.gz"
COUNTRIES = OUT.parent / "countries.tsv"
SKIP = {"PPLX", "PPLH", "PPLQ", "PPLW", "PPLCH"}


def main():
    cities = CACHE / "cities1000.zip"
    names = CACHE / "alternateNamesV2.zip"
    info = CACHE / "countryInfo.txt"
    for f in (cities, names, info):
        if not f.exists():
            sys.exit(f"missing {f} — see the header of this script")

    places = {}
    with zipfile.ZipFile(cities) as z, z.open("cities1000.txt") as raw:
        for line in io.TextIOWrapper(raw, encoding="utf-8"):
            c = line.rstrip("\n").split("\t")
            if len(c) < 15 or c[7] in SKIP:
                continue
            places[c[0]] = dict(lat=float(c[4]), lon=float(c[5]), cc=c[8], pop=int(c[14] or 0), name=c[1], de=None, de_pref=False)

    countries = {}   # geonameid → { iso, name, de }
    for line in info.read_text(encoding="utf-8").splitlines():
        if line.startswith("#"):
            continue
        c = line.split("\t")
        if len(c) > 16 and c[16]:
            countries[c[16]] = dict(iso=c[0], name=c[4], de=None, de_pref=False, de_all=[])

    with zipfile.ZipFile(names) as z, z.open("alternateNamesV2.txt") as raw:
        for line in io.TextIOWrapper(raw, encoding="utf-8"):
            c = line.rstrip("\n").split("\t")
            if len(c) < 8 or c[2] != "de":
                continue
            p = places.get(c[1]) or countries.get(c[1])
            if p is None or c[6] == "1" or c[7] == "1":   # colloquial, historic
                continue
            if "de_all" in p and c[3] not in p["de_all"]:
                p["de_all"].append(c[3])
            preferred = c[4] == "1"
            if p["de"] is None or (preferred and not p["de_pref"]):
                p["de"], p["de_pref"] = c[3], preferred

    OUT.parent.mkdir(parents=True, exist_ok=True)
    rows = 0
    with gzip.open(OUT, "wt", encoding="utf-8", compresslevel=9) as out:
        for gid, p in sorted(places.items(), key=lambda kv: int(kv[0])):
            de = p["de"] if p["de"] and p["de"] != p["name"] else ""
            name = p["name"].replace("\t", " ")
            out.write(f"{gid}\t{p['lat']:.4f}\t{p['lon']:.4f}\t{p['cc']}\t{p['pop']}\t{name}\t{de.replace(chr(9), ' ')}\n")
            rows += 1
    with COUNTRIES.open("w", encoding="utf-8") as out:
        for c in sorted(countries.values(), key=lambda c: c["iso"]):
            de = "|".join(n.replace("|", " ").replace("\t", " ") for n in c["de_all"] if n != c["name"])
            out.write(f"{c['iso']}\t{c['name']}\t{de}\n")
    print(f"{rows} places, {sum(1 for p in places.values() if p['de'] and p['de'] != p['name'])} with a German name → {OUT} ({OUT.stat().st_size // 1024} KB)")


if __name__ == "__main__":
    main()
