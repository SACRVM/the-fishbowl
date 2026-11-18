# seed-photos

A sample photo library for building the Photos app: a few hundred pictures
with the metadata a camera writes (the date taken and its offset, make and
model, GPS, an orientation), videos, Live Photos and edits, spread over
2018–2026 in trips and everyday days. Every picture says its number, date and
place in a corner, so the timeline's order can be checked by eye.

It uploads through the **running host's** Files API into the workspace's
`Photos/Beispiele/<year>/<month>/`; the indexer and the previews pick them up
like any upload. Nothing is written to the data folder directly.

## Usage

```bash
tools/seed-photos/seed-photos.py                    # 600 into the personal workspace
tools/seed-photos/seed-photos.py --space familie    # into a space
tools/seed-photos/seed-photos.py --count 150        # fewer
tools/seed-photos/seed-photos.py --remove           # Photos/Beispiele to the trash
```

- **Key:** `--token`, else `$FISHBOWL_TOKEN`, else the bearer in the repo's
  `.mcp.json`. It needs `write:files` in that workspace.
- **Host:** `--url` (default `http://localhost:7181`, the dev host's plain port).
- **Same library again:** `--seed` (default 7) decides everything; a file
  already at its path is left as it is.
- Needs Python 3 with Pillow and numpy; videos and Live Photos need `ffmpeg`
  (left out without it).

## Base photos

The pictures are cut from base photos in `--bases` (default
`~/.cache/fishbowl-seed-photos/`), named `<scene>-<n>.jpg` — scenes `city`,
`sea`, `snow`, `sunset`, `forest`, `night`, `home`, `food`. Each picture is a
different crop of one, maybe mirrored, its light and colour moved a little;
videos and Live Photos are slow pans over one. The bases are generated once
(the ones in use came from Grok's image model) and stay outside the repo.
Without any, the tool draws simple scenes itself.

## What is in it

| | |
|---|---|
| Trips | Lissabon, Garmisch (twice), Rügen, Paris, Kreta, Kopenhagen, Edinburgh, Barcelona — about half the pictures |
| Everyday | Hamburg: the dog, café tables, walks — the rest, across the years |
| Videos | 12, 6–41 s, `.MOV` with a creation date |
| Live Photos | 10 — `IMG_n.JPG` + a 3 s `IMG_n.MOV` beside it |
| Edits | 6 — `IMG_n_edited.jpg` beside the original |
| Screenshots | 4 PNGs without any metadata |
| Turned | 5 stored sideways with EXIF orientation 6 (upright only if honoured) |
| No offset / no GPS | about 8 % / 12 % |
| Duplicates | 4 exact copies in `Kopien/`, 4 smaller copies in `Geteilt/` (800 px, as a shared album keeps them), 3 bursts of three frames a second apart |
