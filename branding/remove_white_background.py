#!/usr/bin/env python3
"""Remove the white backdrop from the NSCL logo with edge-aware alpha matting.

The source has a flat #FEFEFE backdrop while the cube's lower faces are a genuinely
opaque pale cyan (#CDFDFD). A naive white-to-alpha pass would therefore make those
faces transparent. This script:

1. marks near-neutral white pixels as backdrop;
2. treats the 4-px transition band next to that backdrop as an edge;
3. reconstructs alpha and foreground colour for edge pixels from the nearest solid
   logo colour;
4. leaves all other logo pixels fully opaque.

Run: python3 branding/remove_white_background.py
"""
from collections import deque
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parent
SOURCE = ROOT / "nscl-logo-original.webp"
BG = (254, 254, 254)
BAND = 4
SEARCH_RADIUS = 6


def color_distance_sq(c):
    return sum((c[i] - BG[i]) ** 2 for i in range(3))


def is_core_white(c):
    # The backdrop is #FEFEFE with tiny webp noise. The pale logo faces have
    # R around 205, so they are far from this test and stay opaque.
    return min(c) >= 225 and max(c) - min(c) <= 30


def crop_alpha_bounds(rgba, y_max=None, threshold=1):
    w, h = rgba.size
    if y_max is not None:
        h = min(h, y_max)
    alpha = rgba.getchannel("A")
    box = alpha.crop((0, 0, w, h)).getbbox()
    # getbbox() only considers non-zero values, but our matte may contain very
    # faint edge pixels; use a tiny threshold to avoid a 1-px transparent border.
    if box:
        return box
    return (0, 0, w, h)


def main():
    src = Image.open(SOURCE).convert("RGB")
    w, h = src.size
    n = w * h
    data = list(src.getdata())

    core = bytearray(n)
    for i, c in enumerate(data):
        if is_core_white(c):
            core[i] = 1

    # Distance from the white backdrop inside the foreground (1..BAND).
    dist = bytearray(n)
    frontier = []
    for y in range(h):
        for x in range(w):
            i = y * w + x
            if core[i]:
                continue
            # A foreground pixel immediately next to backdrop is an edge pixel.
            if ((x > 0 and core[i - 1]) or (x + 1 < w and core[i + 1]) or
                    (y > 0 and core[i - w]) or (y + 1 < h and core[i + w])):
                dist[i] = 1
                frontier.append(i)

    for d in range(2, BAND + 1):
        next_frontier = []
        for i in frontier:
            x, y = i % w, i // w
            for nx, ny in ((x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1)):
                if 0 <= nx < w and 0 <= ny < h:
                    ni = ny * w + nx
                    if not core[ni] and dist[ni] == 0:
                        dist[ni] = d
                        next_frontier.append(ni)
        frontier = next_frontier

    print(f"core white: {sum(core)}, edge pixels: {sum(1 for v in dist if v)}")

    # Find a solid foreground colour for every edge pixel. Solid means outside the
    # transition band; if a detail is too thin to contain such a pixel, prefer the
    # most saturated / darkest foreground pixel in its immediate neighbourhood.
    rgba = bytearray(n * 4)
    for i, c in enumerate(data):
        a = 255
        out = c
        if core[i]:
            a = 0
            out = BG
        elif dist[i]:
            x, y = i % w, i // w
            best = None
            best_d = 10 ** 18
            for dy in range(-SEARCH_RADIUS, SEARCH_RADIUS + 1):
                ny = y + dy
                if ny < 0 or ny >= h:
                    continue
                for dx in range(-SEARCH_RADIUS, SEARCH_RADIUS + 1):
                    nx = x + dx
                    if nx < 0 or nx >= w:
                        continue
                    ni = ny * w + nx
                    if core[ni]:
                        continue
                    if dist[ni] == 0:
                        dsq = dx * dx + dy * dy
                        if dsq and dsq < best_d:
                            best_d = dsq
                            best = data[ni]
            if best is None:
                # Thin detail: take the most logo-like pixel in a small window.
                max_d = -1
                for dy in range(-8, 9):
                    ny = y + dy
                    if ny < 0 or ny >= h:
                        continue
                    for dx in range(-8, 9):
                        nx = x + dx
                        if nx < 0 or nx >= w:
                            continue
                        ni = ny * w + nx
                        if not core[ni]:
                            dd = color_distance_sq(data[ni])
                            if dd > max_d:
                                max_d = dd
                                best = data[ni]
            if best is None:
                alpha = 0.0
            else:
                d = [best[k] - BG[k] for k in range(3)]
                den = sum(v * v for v in d)
                if den < 1:
                    alpha = 0.0
                else:
                    num = sum((c[k] - BG[k]) * d[k] for k in range(3))
                    alpha = max(0.0, min(1.0, num / den))
                if alpha <= 0.01:
                    alpha = 0.0
                elif alpha >= 0.99:
                    alpha = 1.0
            if alpha == 0.0:
                a = 0
                out = BG
            elif alpha == 1.0:
                a = 255
                out = c
            else:
                # Unmix the white backdrop where it is numerically safe; very low
                # alpha values amplify webp noise, so use the solid colour there.
                if alpha >= 0.15:
                    un = [BG[k] + (c[k] - BG[k]) / alpha for k in range(3)]
                    if all(-1 <= v <= 256 for v in un):
                        out = tuple(max(0, min(255, round(v))) for v in un)
                    else:
                        out = best
                else:
                    out = best
                a = round(alpha * 255)
        j = i * 4
        rgba[j], rgba[j + 1], rgba[j + 2], rgba[j + 3] = out[0], out[1], out[2], a

    logo = Image.frombytes("RGBA", (w, h), bytes(rgba))

    # Full lockup: tight cut with breathing room.
    bbox = logo.getchannel("A").point(lambda v: 255 if v > 2 else 0).getbbox()
    pad = 24
    full = logo.crop((max(0, bbox[0] - pad), max(0, bbox[1] - pad),
                      min(w, bbox[2] + pad), min(h, bbox[3] + pad)))
    full.save(ROOT / "nscl-logo.png", optimize=True)

    # The cube alone is used for the application icon and the title bar. Remove the
    # wordmark under the cube before finding its box.
    cube = logo.copy()
    cube.paste((0, 0, 0, 0), (0, 705, w, h))
    cbox = cube.getchannel("A").point(lambda v: 255 if v > 2 else 0).getbbox()
    cpad = 20
    cube = cube.crop((max(0, cbox[0] - cpad), max(0, cbox[1] - cpad),
                      min(w, cbox[2] + cpad), min(h, cbox[3] + cpad)))
    cw, ch = cube.size
    side = max(cw, ch)
    mark = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    mark.alpha_composite(cube, ((side - cw) // 2, (side - ch) // 2))
    mark.save(ROOT / "nscl-mark.png", optimize=True)

    print("full logo:", full.size, "mark:", mark.size)

    # Preview composites for visual inspection (not shipped into the app).
    for name, color in (("preview-dark", (12, 24, 30, 255)), ("preview-light", (255, 255, 255, 255))):
        bg = Image.new("RGBA", full.size, color)
        bg.alpha_composite(full)
        bg.convert("RGB").save(ROOT / f"{name}.png")


if __name__ == "__main__":
    main()
