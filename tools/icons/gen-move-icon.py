"""Four-arrow "move" glyph for Motion Studio's Place mode (the dancer card's move button + the Place popover's header
tile; replaces the old pin). White pixel glyph, tinted / placed on an accent tile by the window. Drawn PER SIZE on the
pixel grid (house icon rule: never one master scaled down): a 2 px cross (4 px at 32) centred on the even grid, each arm
ending in a solid arrowhead whose sides are exact 45-degree pixel steps. No anti-aliasing. floor(v + 0.5), never round().

Sizes: the card button picks 16 canvas units x the UI scale (16 @1440p, 24 @4K; 16 below), the popover header tile 20
units (20 / 24 / 32). Every size is even so the cross sits on whole pixels and the four arms are exact rotations.
Usage:  python -I gen-move-icon.py <out_dir>        (out_dir = Resources/motion)
"""
import math
import sys

from PIL import Image

SIZES = (16, 20, 24, 32)
WHITE = (255, 255, 255, 255)


def rnd(v: float) -> int:
    return math.floor(v + 0.5)


def draw(size: int) -> Image.Image:
    im = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    px = im.load()
    w = 2 if size < 28 else 4          # stroke (even: centred exactly on the even grid)
    m = max(1, rnd(size / 16))         # margin from the tile edge to each arrow tip
    h = rnd(size * 0.19)               # arrowhead rows; row k is w + 2k wide (45-degree sides), so heads never touch
    c = size // 2                      # the stroke covers c - w/2 .. c + w/2 - 1

    def fill(x0: int, x1: int, y: int) -> None:
        for x in range(max(0, x0), min(size - 1, x1) + 1):
            if 0 <= y < size:
                px[x, y] = WHITE

    # vertical shaft (full length) + the TOP arrowhead; the other three arms are exact 90-degree rotations of it
    for y in range(m, size - m):
        fill(c - w // 2, c + w // 2 - 1, y)
    for k in range(h):
        fill(c - w // 2 - k, c + w // 2 - 1 + k, m + k)
    top = im.copy()
    for rot in (Image.Transpose.ROTATE_90, Image.Transpose.ROTATE_180, Image.Transpose.ROTATE_270):
        im.alpha_composite(top.transpose(rot))
    return im


def main() -> None:
    out = sys.argv[1]
    for s in SIZES:
        draw(s).save(f"{out}/move-{s}.png")


if __name__ == "__main__":
    main()
