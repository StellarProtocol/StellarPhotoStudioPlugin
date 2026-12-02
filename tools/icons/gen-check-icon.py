"""Check mark for Motion Studio's green "done" lines (Use this song / Save setup / Arms fixed / Moved): the "✓" character
(U+2713) is NOT in the game UI font (renders blank, KB Stellar-Design-Language.md), so the mark is a pre-drawn white glyph
tinted green by ImageElement.Tint. Drawn PER SIZE on the pixel grid (house icon rule: never one master scaled down):
whole-pixel w x w blocks stepped along exact 45-degree runs, no anti-aliasing. floor(v + 0.5), never round().

Sizes: 14 canvas units -> 10/11 px @1080p, 14 @1440p, 21 @4K; + 12/16/18/24 spares.
Usage:  python -I gen-check-icon.py <out_dir>        (out_dir = Resources/motion)
"""
import math
import sys

from PIL import Image

SIZES = (10, 11, 12, 14, 16, 18, 21, 24)
WHITE = (255, 255, 255, 255)


def rnd(v: float) -> int:
    return math.floor(v + 0.5)


def draw(size: int) -> Image.Image:
    im = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    px = im.load()
    w = max(2, rnd(size / 7))   # stroke: 2 px up to 17, 3 px at 18-24

    def block(x: int, y: int) -> None:
        for yy in range(y, y + w):
            for xx in range(x, x + w):
                if 0 <= xx < size and 0 <= yy < size:
                    px[xx, yy] = WHITE

    # short leg down-right from the left, long leg up-right to the top-right corner (exact 45 degrees: dx == dy)
    short = rnd(size * 0.24)
    long_ = rnd(size * 0.50)
    x0 = rnd(size * 0.10)
    y0 = rnd(size * 0.50) - w // 2
    for i in range(short + 1):
        block(x0 + i, y0 + i)
    xb, yb = x0 + short, y0 + short
    for i in range(long_ + 1):
        block(xb + i, yb - i)
    return im


def main() -> None:
    out = sys.argv[1]
    for s in SIZES:
        draw(s).save(f"{out}/check-{s}.png")


if __name__ == "__main__":
    main()
