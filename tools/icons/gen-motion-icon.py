"""Header glyph for the Motion Player window: a dancing figure (head, one arm up, one arm out-and-down, legs apart),
redrawn PER SIZE on the pixel grid (house icon rule, Stellar-Design-Language.md: never one master scaled down — thin
strokes go soft grey). White flat glyph on transparent; the accent tile behind it is drawn by the plugin.

Every stroke is built from whole-pixel w x w blocks stepped one pixel at a time, and only horizontal, vertical and exact
45-degree runs are used, so limbs are clean stairs with no anti-aliasing. The head is an aliased disc. Coordinate maths
uses floor(v + 0.5), NOT round() (banker's rounding snaps neighbouring sizes inconsistently).

Usage:  python -I gen-motion-icon.py <out_dir> [--contact <sheet.png>] [--tile <motionstudio-icon.png>]

Copied from StellarExperimentPlugin tools/icons (Motion Player). Photo Studio: <out_dir> = Resources/motion; --tile also
writes the 128 px Motion Studio launcher-tile glyph (white on transparent, like photostudio-icon.png), drawn at 128 on
the pixel grid the same way, never scaled.
"""
import math
import sys

from PIL import Image

SIZES = (16, 18, 24, 32, 36, 48, 64)   # glyph = 24 canvas units: 18 @1080p, 24 @1440p, 36 @4K, + 16/32/64 spares
WHITE = (255, 255, 255, 255)


def rnd(v: float) -> int:
    return math.floor(v + 0.5)


def draw(size: int) -> Image.Image:
    im = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    px = im.load()
    w = max(2, rnd(size / 11))   # stroke: 2 px up to 21, 3 px at 24-32, 4 px at 36-48, 6 px at 64

    def block(x: int, y: int) -> None:
        for yy in range(y, y + w):
            for xx in range(x, x + w):
                if 0 <= xx < size and 0 <= yy < size:
                    px[xx, yy] = WHITE

    # Runs are given by a start block (top-left of a w x w block) and a direction + step count, so 45-degree limbs stay
    # exact at every size (dx == dy by construction).
    def run(x: int, y: int, dx: int, dy: int, n: int) -> tuple:
        for i in range(n + 1):
            block(x + dx * i, y + dy * i)
        return x + dx * n, y + dy * n

    cx = rnd(size * 0.50 - w / 2)          # torso column (block left edge)
    top = rnd(size * 0.36)                 # neck
    hip = rnd(size * 0.60)
    # torso
    run(cx, top, 0, 1, hip - top)
    # right arm: up-right 45 degrees from the shoulder (the "disco" arm)
    sh = top + max(1, rnd(size * 0.04))
    arm = rnd(size * 0.30)
    run(cx, sh, 1, -1, arm)
    # left arm: out to the left, then down 45 degrees (hand on the beat)
    ax, ay = run(cx, sh, -1, 0, rnd(size * 0.16))
    run(ax, ay, -1, 1, rnd(size * 0.12))
    # legs: 45 degrees apart, then straight down to the floor line
    leg = rnd(size * 0.17)
    floor_y = size - w - max(0, rnd(size * 0.02))
    lx, ly = run(cx, hip, -1, 1, leg)
    run(lx, ly, 0, 1, max(0, floor_y - ly))
    rx, ry = run(cx, hip, 1, 1, leg)
    run(rx, ry, 0, 1, max(0, floor_y - ry))

    # head: aliased disc left of the raised arm, clear of it
    r = max(size * 0.13, 2.7)   # small sizes: keep the head a readable dot, not a 2 px speck
    hx = size * 0.40
    hy = size * 0.16
    for y in range(size):
        for x in range(size):
            if (x + 0.5 - hx) ** 2 + (y + 0.5 - hy) ** 2 <= r * r:
                px[x, y] = WHITE
    return im


def contact(images, path: str) -> None:
    # x4 nearest-neighbour review sheet on a teal and a pink accent tile, so the pixel grid is visible.
    zoom, pad = 4, 8
    width = sum(s * zoom + pad for s in SIZES) + pad
    height = 2 * max(SIZES) * zoom + 3 * pad
    sheet = Image.new("RGBA", (width, height), (35, 41, 47, 255))
    for row, accent in enumerate(((95, 184, 196, 255), (200, 80, 143, 255))):
        x = pad
        for s, im in zip(SIZES, images):
            tile = Image.new("RGBA", (s, s), accent)
            tile.alpha_composite(im)
            sheet.paste(tile.resize((s * zoom, s * zoom), Image.NEAREST), (x, pad + row * (max(SIZES) * zoom + pad)))
            x += s * zoom + pad
    sheet.save(path)


def main() -> None:
    out = sys.argv[1]
    images = []
    for s in SIZES:
        im = draw(s)
        im.save(f"{out}/motionplayer-{s}.png")
        images.append(im)
    if "--tile" in sys.argv:
        draw(128).save(sys.argv[sys.argv.index("--tile") + 1])
    if "--contact" in sys.argv:
        contact(images, sys.argv[sys.argv.index("--contact") + 1])


if __name__ == "__main__":
    main()
