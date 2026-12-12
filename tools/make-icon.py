"""Builds DiskBurst.ico and wwwroot/icon.png from the logo PNGs in assets/.

Small sizes (<= 32 px) use the plain logo, because the "DB" text turns to mush there; larger sizes use the logo with
text. Run from the repo root:  python tools/make-icon.py   (needs Pillow)
"""
import io
import struct
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
LARGE = ROOT / "assets" / "DiskBurstLogo.png"        # with "DB"
SMALL = ROOT / "assets" / "DiskBurstLogoNoText.png"  # plain
SMALL_MAX = 32
ICO_SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]


def load(path: Path) -> Image.Image:
    im = Image.open(path).convert("RGBA")
    return im.crop(im.getbbox())  # trim transparent margin so small sizes use every pixel


def render(src: Image.Image, size: int) -> Image.Image:
    return src.resize((size, size), Image.LANCZOS)


def write_ico(path: Path, images: list[Image.Image]) -> None:
    # ICO with PNG-compressed entries (supported since Windows Vista for every size).
    blobs = []
    for im in images:
        buf = io.BytesIO()
        im.save(buf, "PNG", optimize=True)
        blobs.append(buf.getvalue())
    header = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries = b""
    for im, blob in zip(images, blobs):
        w = 0 if im.width >= 256 else im.width
        entries += struct.pack("<BBBBHHII", w, w, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)
    path.write_bytes(header + entries + b"".join(blobs))


def main() -> None:
    large, small = load(LARGE), load(SMALL)
    images = [render(small if s <= SMALL_MAX else large, s) for s in ICO_SIZES]
    write_ico(ROOT / "DiskBurst.ico", images)
    render(large, 256).save(ROOT / "wwwroot" / "icon.png", optimize=True)
    print("wrote DiskBurst.ico", ICO_SIZES, "and wwwroot/icon.png (256 px)")


if __name__ == "__main__":
    main()
