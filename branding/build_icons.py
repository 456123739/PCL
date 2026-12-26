#!/usr/bin/env python3
"""Build NSCL app icons from the supplied transparent logo assets.

The four-letter cube is kept for 48px+ icons, while Windows' tiny 16-40px
frames use a simplified ink tile with the wordmark 'N' and its heartbeat
line so the icon stays legible on light and dark taskbars.
"""
from io import BytesIO
from pathlib import Path

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent
REPO = ROOT.parent
ASSETS = REPO / "Plain Craft Launcher 2" / "Images"
LOGO = ROOT / "nscl-logo.png"
MARK = ROOT / "nscl-mark.png"
LOGO_IMAGE = Image.open(LOGO).convert("RGBA")

INK = (3, 45, 58, 255)
CYAN = (0, 247, 255, 255)
N_CROP = (42, 643, 221, 802)  # wordmark N + heartbeat line in nscl-logo.png


def make_tile(size: int) -> Image.Image:
    """Render one simplified rounded-ink-tile icon at an exact pixel size."""
    ss = 4
    hi = size * ss
    pad = max(1, round(hi * 0.0625))
    tile_size = hi - pad * 2
    radius = round(tile_size * 0.22)

    tile = Image.new("RGBA", (hi, hi), (0, 0, 0, 0))
    d = ImageDraw.Draw(tile)
    d.rounded_rectangle((pad, pad, pad + tile_size - 1, pad + tile_size - 1), radius=radius, fill=INK)

    alpha = LOGO_IMAGE.crop(N_CROP).getchannel("A")
    target_w = max(1, round(tile_size * 0.78))
    target_h = max(1, round(alpha.height * target_w / alpha.width))
    alpha = alpha.resize((target_w, target_h), Image.Resampling.LANCZOS)
    ink = Image.new("RGBA", alpha.size, CYAN)
    ink.putalpha(alpha)
    tile.alpha_composite(ink, ((hi - target_w) // 2, (hi - target_h) // 2))
    return tile.resize((size, size), Image.Resampling.LANCZOS)


def save_png(image: Image.Image, path: Path):
    image.save(path, optimize=True)


def build_ico(frames: list[tuple[int, Image.Image]]):
    """Write an ICO container whose per-size frames can have distinct artwork."""
    frames = sorted(frames, key=lambda item: item[0])
    blobs = []
    for size, image in frames:
        bio = BytesIO()
        image.save(bio, format="PNG", optimize=True)
        blobs.append((size, bio.getvalue()))

    header = bytearray((0, 0, 1, 0, len(blobs) & 0xFF, (len(blobs) >> 8) & 0xFF))
    directory = bytearray()
    offset = 6 + 16 * len(blobs)
    for size, blob in blobs:
        w = 0 if size >= 256 else size
        h = 0 if size >= 256 else size
        directory += bytes((w, h, 0, 0, 1, 0, 32, 0))
        directory += len(blob).to_bytes(4, "little")
        directory += offset.to_bytes(4, "little")
        offset += len(blob)
    out = ASSETS / "icon.ico"
    out.write_bytes(bytes(header + directory + b"".join(blob for _, blob in blobs)))


def main():
    tile_master = make_tile(256)
    save_png(tile_master, ROOT / "nscl-app-icon.png")

    # 16-40 px: simplified N tile; 48 px and above: the full cube mark.
    frames = [(s, make_tile(s)) for s in (16, 20, 24, 32, 40)]
    cube = Image.open(MARK).convert("RGBA")
    for s in (48, 64, 96, 128, 256):
        frames.append((s, cube.resize((s, s), Image.Resampling.LANCZOS)))
    build_ico(frames)

    save_png(make_tile(96), ASSETS / "TitleLogo.png")
    save_png(make_tile(128), ASSETS / "Heads" / "Logo.png")
    print("built icon.ico, TitleLogo.png, Heads/Logo.png and branding/nscl-app-icon.png")


if __name__ == "__main__":
    main()
