# /// script
# requires-python = ">=3.12"
# dependencies = ["pillow==12.3.0"]
# ///

"""Draw the Explorer icons the installer registers, one per file type.

Every icon is the app tile from src/Images/Resources/logo.png with a coloured band
across the bottom. From 32 px up the band also carries a short format label; below
that only the colour is readable, so the label is left out.

The names here are the icon names in the FileTypes table of installer/Images.iss.
Run it again after the app mark changes: py -3.12 scripts/New-FileTypeIcons.py
"""

from __future__ import annotations

import argparse
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont

FRAME_SIZES = (16, 20, 24, 32, 40, 48, 64, 256)
SMALLEST_LABELLED_FRAME = 32

# Icon name: (label, band colour, label colour)
FILE_TYPES = {
    "jpeg": ("JPEG", "#2f9e44", "#ffffff"),
    "png": ("PNG", "#1c7ed6", "#ffffff"),
    "gif": ("GIF", "#d6336c", "#ffffff"),
    "webp": ("WEBP", "#0ca678", "#ffffff"),
    "heic": ("HEIC", "#ffa94d", "#1b1b1b"),
    "avif": ("AVIF", "#e8590c", "#ffffff"),
    "jxl": ("JXL", "#e03131", "#ffffff"),
    "tiff": ("TIFF", "#7048e8", "#ffffff"),
    "raw": ("RAW", "#ffd43b", "#1b1b1b"),
    "psd": ("PSD", "#22b8cf", "#1b1b1b"),
    "svg": ("SVG", "#be4bdb", "#ffffff"),
    "comic": ("COMIC", "#a9e34b", "#1b1b1b"),
    "document": ("PAGE", "#ced4da", "#1b1b1b"),
}

MASTER = 1024
TILE_MARGIN = 24
TILE_RADIUS = 236
BAND_TOP = 648
MARK_SIZE = 560
MARK_CENTER = (MASTER // 2, (TILE_MARGIN + BAND_TOP) // 2 + 8)
# Where the tile and the mark sit in logo.png, and the tile gradient from icon.svg.
LOGO_MARK_BOX = (190, 190, 834, 834)
TILE_GRADIENT = ((0.0, (22, 33, 59)), (0.58, (11, 16, 32)), (1.0, (7, 11, 20)))


def tile_mask() -> Image.Image:
    mask = Image.new("L", (MASTER, MASTER), 0)
    box = (TILE_MARGIN, TILE_MARGIN, MASTER - TILE_MARGIN - 1, MASTER - TILE_MARGIN - 1)
    ImageDraw.Draw(mask).rounded_rectangle(box, radius=TILE_RADIUS, fill=255)
    return mask


def tile_surface() -> Image.Image:
    """The tile's diagonal gradient, without the mark."""
    ramp = []
    for step in range(256):
        position = step / 255
        for (start, low), (end, high) in zip(TILE_GRADIENT, TILE_GRADIENT[1:]):
            if position <= end:
                share = (position - start) / (end - start)
                ramp.append(tuple(round(a + (b - a) * share) for a, b in zip(low, high)))
                break
    across = Image.linear_gradient("L").rotate(90).resize((MASTER, MASTER))
    down = Image.linear_gradient("L").resize((MASTER, MASTER))
    diagonal = Image.blend(across, down, 0.5)
    channels = [diagonal.point([colour[index] for colour in ramp]) for index in range(3)]
    return Image.merge("RGB", channels)


def feathered(size: int) -> Image.Image:
    """Fade the mark's own background out so it blends into the tile."""
    inset = size // 24
    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        (inset, inset, size - inset - 1, size - inset - 1), radius=size // 8, fill=255
    )
    return mask.filter(ImageFilter.GaussianBlur(size / 48))


def draw_master(logo: Image.Image, band_colour: str) -> Image.Image:
    tile = tile_surface()
    mark = logo.convert("RGB").crop(LOGO_MARK_BOX).resize((MARK_SIZE, MARK_SIZE), Image.Resampling.LANCZOS)
    corner = (MARK_CENTER[0] - MARK_SIZE // 2, MARK_CENTER[1] - MARK_SIZE // 2)
    tile.paste(mark, corner, feathered(MARK_SIZE))
    ImageDraw.Draw(tile).rectangle((0, BAND_TOP, MASTER, MASTER), fill=band_colour)
    tile.putalpha(tile_mask())
    return tile


def draw_label(frame: Image.Image, label: str, colour: str, font_path: Path) -> None:
    """Draw at the frame's own size: a label scaled down from the master turns to mush."""
    size = frame.width
    top = size * BAND_TOP / MASTER
    bottom = size * (MASTER - TILE_MARGIN) / MASTER
    widest = size * 0.80
    tallest = (bottom - top) * 0.60
    for points in range(size, 4, -1):
        font = ImageFont.truetype(str(font_path), points)
        left, upper, right, lower = font.getbbox(label)
        if right - left <= widest and lower - upper <= tallest:
            break
    x = round((size - (right - left)) / 2 - left)
    y = round((top + bottom) / 2 - (lower + upper) / 2)
    ImageDraw.Draw(frame).text((x, y), label, font=font, fill=colour)


def draw_frames(logo: Image.Image, label: str, band: str, text: str, font_path: Path) -> list[Image.Image]:
    master = draw_master(logo, band)
    frames = []
    for size in FRAME_SIZES:
        # Lanczos rings, which leaves faint specks in the corners that should be empty.
        frame = master.resize((size, size), Image.Resampling.BOX)
        if size >= SMALLEST_LABELLED_FRAME:
            draw_label(frame, label, text, font_path)
        frames.append(frame)
    return frames


def main() -> int:
    resources = Path(__file__).resolve().parents[1] / "src" / "Images" / "Resources"
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=resources / "FileTypes")
    parser.add_argument("--font", type=Path, default=Path("C:/Windows/Fonts/segoeuib.ttf"))
    args = parser.parse_args()

    args.output.mkdir(parents=True, exist_ok=True)
    with Image.open(resources / "logo.png") as source:
        logo = source.convert("RGBA")
    for name, (label, band, text) in FILE_TYPES.items():
        frames = draw_frames(logo, label, band, text, args.font)
        target = args.output / f"{name}.ico"
        frames[-1].save(
            target,
            format="ICO",
            sizes=[(size, size) for size in FRAME_SIZES],
            append_images=frames[:-1],
        )
        print(f"{target} ({target.stat().st_size:,} bytes)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
