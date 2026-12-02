"""Draw Motion Studio's pixel glyphs and contact sheet with Pillow.

Run with the conda Python executable. Output goes beside this script.
Each recipe gives the coordinates for that raster's own pixel grid.
Path points anchor the top-left of a square pen, and discs sample pixel centres.
"""

from math import floor
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont


SIZES = (16, 18, 24, 32, 36, 48, 64)
STROKE = {16: 2, 18: 2, 24: 2, 32: 3, 36: 3, 48: 4, 64: 6, 128: 9}
WHITE = (255, 255, 255, 255)

# Head (centre x, centre y, radius), spine, arms and legs.
DANCER = {
    16: (
        (6.8, 3.4, 2.1),
        ((7, 7), (6, 8), (6, 10)),
        (((7, 7), (4, 7), (2, 9)), ((7, 7), (12, 2))),
        (((6, 10), (4, 12), (4, 13), (3, 13)), ((6, 10), (8, 10), (10, 8), (13, 11))),
    ),
    18: (
        (7.4, 3.9, 2.45),
        ((8, 8), (7, 9), (7, 11)),
        (((8, 8), (5, 8), (2, 11)), ((8, 8), (14, 2))),
        (((7, 11), (5, 13), (5, 15), (3, 15)), ((7, 11), (9, 11), (12, 8), (15, 11), (15, 12))),
    ),
    24: (
        (10.4, 5, 3.2),
        ((11, 10), (9, 12), (9, 15)),
        (((11, 10), (7, 10), (3, 14)), ((11, 10), (18, 3))),
        (((9, 15), (6, 18), (6, 21), (4, 21)), ((9, 15), (12, 15), (16, 11), (20, 15), (20, 17))),
    ),
    32: (
        (13.3, 6.35, 4.05),
        ((14, 13), (12, 15), (12, 20)),
        (((14, 13), (9, 13), (4, 18)), ((14, 13), (24, 3))),
        (((12, 20), (8, 24), (8, 28), (5, 28)), ((12, 20), (16, 20), (22, 14), (27, 19), (27, 22))),
    ),
    36: (
        (15.1, 7.35, 4.65),
        ((16, 15), (13, 18), (13, 23)),
        (((16, 15), (10, 15), (4, 21)), ((16, 15), (28, 3))),
        (((13, 23), (9, 27), (9, 31), (6, 31)), ((13, 23), (18, 23), (25, 16), (31, 22), (31, 25))),
    ),
    48: (
        (20, 9.7, 6.25),
        ((21, 20), (17, 24), (17, 30)),
        (((21, 20), (13, 20), (5, 28)), ((21, 20), (36, 5))),
        (((17, 30), (11, 36), (11, 42), (7, 42)), ((17, 30), (24, 30), (33, 21), (41, 29), (41, 33))),
    ),
    64: (
        (26.1, 12, 8.25),
        ((28, 26), (23, 31), (23, 39)),
        (((28, 26), (17, 26), (6, 37)), ((28, 26), (48, 6))),
        (((23, 39), (15, 47), (15, 55), (10, 55)), ((23, 39), (33, 39), (44, 28), (54, 38), (54, 44))),
    ),
    128: (
        (53.5, 32, 12.5),
        ((57, 51), (48, 60), (48, 72)),
        (((57, 51), (41, 51), (25, 67)), ((57, 51), (86, 22))),
        (((48, 72), (31, 89), (31, 96), (22, 96)), ((48, 72), (67, 72), (87, 52), (105, 70), (105, 79))),
    ),
}

# Note disc and flag (stem x, top y, bottom y, flag steps, pen).
NOTE = {
    16: ((2, 5.65, 1.45), (2, 2, 5, 1, 1)),
    18: ((2, 6, 1.55), (2, 2, 5, 1, 1)),
    24: ((3.5, 7.75, 2), (4, 3, 7, 1, 1)),
    32: ((3.75, 10, 2.5), (4, 3, 9, 1, 2)),
    36: ((4.25, 11.75, 2.75), (5, 4, 11, 2, 2)),
    48: ((5.75, 15.75, 3.75), (6, 5, 14, 3, 3)),
    64: ((7.75, 20.75, 4.75), (8, 6, 19, 4, 4)),
    128: ((22, 43.5, 8.5), (25, 22, 41, 7, 6)),
}

# Head disc, closed bust outline and plus (centre block x, y and reach).
CLONE = {
    16: ((5.5, 4.25, 2.65), ((1, 13), (1, 11), (4, 8), (6, 8), (9, 11), (9, 13)), (11, 5, 2)),
    18: ((6.25, 4.75, 2.95), ((1, 15), (1, 12), (4, 9), (7, 9), (10, 12), (10, 15)), (13, 5, 2)),
    24: ((8.5, 6.25, 3.85), ((2, 20), (2, 16), (6, 12), (9, 12), (13, 16), (13, 20)), (17, 7, 3)),
    32: ((11.25, 8.5, 5.25), ((3, 27), (3, 21), (8, 16), (12, 16), (17, 21), (17, 27)), (22, 9, 4)),
    36: ((12.5, 9.25, 6), ((3, 31), (3, 24), (9, 18), (14, 18), (20, 24), (20, 31)), (26, 10, 5)),
    48: ((17, 12.25, 8), ((4, 41), (4, 32), (12, 24), (18, 24), (26, 32), (26, 41)), (34, 14, 6)),
    64: ((22.5, 16.5, 10.5), ((5, 54), (5, 42), (15, 32), (24, 32), (34, 42), (34, 54)), (45, 18, 8)),
}

# Left outer contour from brow to chin, left eye (x, y, vertical run length)
# and left edge of the smile (x, y, drop in steps). The other half is mirrored.
CREATURE = {
    16: (((6, 5), (3, 2), (2, 2), (1, 3), (1, 10), (4, 13)), (4, 8, 0), (6, 10, 1)),
    18: (((7, 5), (4, 2), (3, 2), (1, 4), (1, 11), (4, 14)), (5, 8, 0), (7, 10, 1)),
    24: (((9, 7), (5, 3), (4, 3), (2, 5), (2, 15), (6, 19)), (6, 10, 1), (8, 14, 2)),
    32: (((12, 9), (7, 4), (6, 4), (3, 7), (3, 20), (8, 25)), (8, 13, 1), (11, 18, 2)),
    36: (((13, 10), (7, 4), (6, 4), (3, 7), (3, 23), (9, 29)), (9, 15, 1), (12, 21, 3)),
    48: (((18, 14), (10, 6), (8, 6), (4, 10), (4, 30), (12, 38)), (12, 19, 2), (16, 28, 4)),
    64: (((23, 18), (13, 8), (11, 8), (5, 14), (5, 39), (16, 50)), (16, 25, 3), (21, 37, 5)),
}


def half_up(value):
    return floor(value + 0.5)


class PixelGrid:
    def __init__(self, size):
        self.size = size
        self.stroke = STROKE[size]
        self.image = Image.new("RGBA", (size, size))
        self.draw = ImageDraw.Draw(self.image)

    def path(self, points, *, stroke=None):
        pen = self.stroke if stroke is None else stroke
        for (x, y), (end_x, end_y) in zip(points, points[1:]):
            dx, dy = end_x - x, end_y - y
            if dx and dy and abs(dx) != abs(dy):
                raise ValueError(f"Off-grid direction in {self.size}px path: {points}")
            step_x = (dx > 0) - (dx < 0)
            step_y = (dy > 0) - (dy < 0)
            for step in range(max(abs(dx), abs(dy)) + 1):
                left, top = x + step_x * step, y + step_y * step
                if not (0 <= left <= self.size - pen and 0 <= top <= self.size - pen):
                    raise ValueError(f"Path exceeds {self.size}px canvas: {points}")
                self.draw.rectangle((left, top, left + pen - 1, top + pen - 1), fill=WHITE)

    def disc(self, cx, cy, radius):
        for y in range(self.size):
            for x in range(self.size):
                if (x + 0.5 - cx) ** 2 + (y + 0.5 - cy) ** 2 <= radius ** 2:
                    self.draw.point((x, y), fill=WHITE)


def motionstudio(size):
    grid = PixelGrid(size)
    head, spine, arms, legs = DANCER[size]
    grid.disc(*head)
    for points in (spine, *arms, *legs):
        grid.path(points)
    notehead, (x, top, bottom, flag, pen) = NOTE[size]
    grid.disc(*notehead)
    grid.path(((x, bottom), (x, top), (x + flag, top + flag)), stroke=pen)
    return grid.image


def clone(size):
    grid = PixelGrid(size)
    head, bust, (x, y, reach) = CLONE[size]
    grid.disc(*head)
    grid.path((*bust, bust[0]))
    grid.path(((x - reach, y), (x + reach, y)))
    grid.path(((x, y - reach), (x, y + reach)))
    return grid.image


def monster(size):
    grid = PixelGrid(size)
    side, (eye_x, eye_y, eye_rise), (mouth_x, mouth_y, drop) = CREATURE[size]
    mirror = size - grid.stroke
    outline = (*side, *((mirror - x, y) for x, y in reversed(side)), side[0])
    grid.path(outline)
    for x in (eye_x, mirror - eye_x):
        grid.path(((x, eye_y), (x, eye_y + eye_rise)))

    # The tiny smile uses a whole-pixel bend so the corners stay connected.
    mouth_stroke = 1 if size == 16 else max(2, grid.stroke - 1)
    right = size - mouth_stroke - mouth_x
    corner = 0 if size == 16 else drop
    grid.path(((mouth_x, mouth_y), (mouth_x + corner, mouth_y + drop),
               (right - corner, mouth_y + drop), (right, mouth_y)), stroke=mouth_stroke)
    return grid.image


TITLES = {"motionstudio": "Motion Studio", "clone": "Add player", "monster": "Add monster"}
ACCENTS = (("Pink", "#E0559F"), ("Teal", "#5FB8C4"))
TILE_SIDE = {16: 40, 18: 40, 24: 40, 32: 40, 36: 40, 48: 56, 64: 74, 128: 148}
MARGIN = 24
GAP = 12


def draw_sample(sheet, x, y, icon, accent, zoom):
    side = TILE_SIDE[icon.width]
    tile = Image.new("RGBA", (side, side))
    ImageDraw.Draw(tile).rounded_rectangle(
        (0, 0, side - 1, side - 1), radius=half_up(side * 0.2), fill=accent
    )
    left = (side - icon.width) // 2
    tile.alpha_composite(icon, (left, left))
    if zoom != 1:
        tile = tile.resize((side * zoom, side * zoom), Image.Resampling.NEAREST)
    sheet.paste(tile, (x, y), tile)


def contact_sheet(path, glyphs, launcher):
    columns = {}
    x = MARGIN
    for size in SIZES:
        columns[size] = x
        x += 5 * TILE_SIDE[size] + GAP + 20
    width = x - 20 + MARGIN
    row_height = 4 * TILE_SIDE[64] + 37
    group_height = 2 * row_height + 74
    launcher_y = 100 + len(TITLES) * group_height
    launcher_zoom_height = 4 * TILE_SIDE[128]
    height = launcher_y + launcher_zoom_height + 95
    sheet = Image.new("RGB", (width, height), "#14191F")
    draw = ImageDraw.Draw(sheet)
    title = ImageFont.load_default(size=28)
    heading = ImageFont.load_default(size=19)
    label = ImageFont.load_default(size=14)
    bright, muted, rule = "#F0F4F5", "#B8C4CD", "#354049"
    draw.text((MARGIN, 20), "Motion Studio glyphs", font=title, fill=bright)
    draw.text((MARGIN, 61), "White pixel glyphs on pink and teal accent tiles", font=label, fill=muted)

    for index, (stem, name) in enumerate(TITLES.items()):
        top = 100 + index * group_height
        draw.line((MARGIN, top, width - MARGIN, top), fill=rule)
        draw.text((MARGIN, top + 13), name, font=heading, fill=bright)
        for size, x in columns.items():
            draw.text((x, top + 45), f"{size} px   /   1:1 and 4x", font=label, fill=muted)
        for row, (color, accent) in enumerate(ACCENTS):
            y = top + 71 + row * row_height
            draw.text((MARGIN, y), f"{name} · {color}", font=label, fill=bright)
            for size, x in columns.items():
                icon = glyphs[stem, size]
                side = TILE_SIDE[size]
                draw_sample(sheet, x, y + 22, icon, accent, 1)
                draw_sample(sheet, x + side + GAP, y + 22, icon, accent, 4)

    draw.line((MARGIN, launcher_y, width - MARGIN, launcher_y), fill=rule)
    draw.text((MARGIN, launcher_y + 13), "Motion Studio launcher", font=heading, fill=bright)
    for column, (color, accent) in enumerate(ACCENTS):
        side = TILE_SIDE[128]
        x = MARGIN + column * (5 * side + GAP + 32)
        y = launcher_y + 66
        draw.text((x, y - 23), f"{color} · 128 px   /   1:1 and 4x", font=label, fill=muted)
        draw_sample(sheet, x, y, launcher, accent, 1)
        draw_sample(sheet, x + side + GAP, y, launcher, accent, 4)

    sheet.save(path, optimize=True)


def main():
    out = Path(__file__).resolve().parent
    glyphs = {}
    for render in (motionstudio, clone, monster):
        for size in SIZES:
            glyph = render(size)
            glyph.save(out / f"{render.__name__}-{size}.png")
            glyphs[render.__name__, size] = glyph

    launcher = motionstudio(128)
    launcher.save(out / "motionstudio-icon.png")
    contact_sheet(out / "preview.png", glyphs, launcher)


if __name__ == "__main__":
    main()
