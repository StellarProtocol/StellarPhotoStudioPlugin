"""White movie-camera glyph for Motion Studio's camera-base Place popover header tile (accent tile, 20 canvas units).
Side view, lens to the right: a box body, two film reels on top, a lens hood flaring right. Drawn PER SIZE on the pixel
grid (house icon rule: never one master scaled down) from per-size integer geometry, no anti-aliasing (crisp at 1:1).

Sizes: the header tile picks 20 units x the UI scale -> 20 @1440p, 24 / 32 above (MotionStudio.CameraBase.cs MpCamHeadPng).
Usage:  python -I gen-camera-icon.py <out_dir>        (out_dir = Resources/motion)
"""
import sys

from PIL import Image

WHITE = (255, 255, 255, 255)

# size: (body x0, x1, y0, y1), reels [(cx, cy, r)], hood (x0, x1, half-height at x0, half-height at x1), hub r (0 = none)
GEOM = {
    20: ((1, 12, 9, 17), [(3.5, 5.5, 2.9), (9.5, 5.5, 2.9)], (13, 18, 1, 4), 0),
    24: ((1, 15, 11, 19), [(4.5, 6.5, 3.4), (11.5, 6.5, 3.4)], (16, 22, 1, 4), 0),
    32: ((2, 20, 14, 26), [(6.5, 8.5, 4.4), (16.5, 8.5, 4.4)], (21, 29, 2, 6), 1.5),
}


def draw(size: int) -> Image.Image:
    (bx0, bx1, by0, by1), reels, (hx0, hx1, h0, h1), hub = GEOM[size]
    im = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    px = im.load()
    for y in range(by0, by1 + 1):
        for x in range(bx0, bx1 + 1):
            if (x in (bx0, bx1)) and (y in (by0, by1)):
                continue  # 1 px rounded corners
            px[x, y] = WHITE
    for cx, cy, r in reels:
        for y in range(size):
            for x in range(size):
                d2 = (x + 0.5 - cx) ** 2 + (y + 0.5 - cy) ** 2
                if d2 <= r * r and y < by0 - (0 if size < 32 else 1) and not (hub and d2 <= hub * hub):
                    px[x, y] = WHITE
    cy = (by0 + by1) / 2.0
    for x in range(hx0, hx1 + 1):
        hh = h0 + (h1 - h0) * (x - hx0) / max(1, hx1 - hx0)
        hh = int(hh + 0.5)
        for y in range(int(cy) - hh, int(cy) + hh + 1):   # body rows are odd in count: cy is a whole row
            if 0 <= y < size:
                px[x, y] = WHITE
    return im


def main() -> None:
    out = sys.argv[1]
    for s in GEOM:
        draw(s).save(f"{out}/camera-{s}.png")


if __name__ == "__main__":
    main()
