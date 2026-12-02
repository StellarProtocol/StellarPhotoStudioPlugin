"""Draw the three Motion Studio glyph sets and their Pillow contact sheet.

Run with a Python installation that has Pillow. Files are written beside this
script. Each recipe is drawn on its own pixel grid. Only the preview is zoomed.
"""

from math import floor
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont


SIZES = (16, 18, 24, 32, 36, 48, 64, 128)
WHITE = (255, 255, 255, 255)
TRANSPARENT = (0, 0, 0, 0)

# Head disc, limb width, torso width, torso, two arms, and two legs.
DANCER = {
    16: ((8, 4, 2.05), 2, 3, ((6, 7), (6, 9), (7, 10)),
         ((2, 4), (2, 5), (4, 7), (6, 7)), ((12, 3), (12, 5), (10, 7), (8, 7)),
         ((7, 10), (4, 13), (3, 13)), ((8, 10), (10, 10), (13, 13))),
    18: ((9, 4.5, 2.5), 2, 3, ((7, 8), (7, 10), (8, 11)),
         ((3, 4), (3, 6), (5, 8), (7, 8)), ((13, 3), (13, 6), (11, 8), (9, 8)),
         ((8, 11), (5, 14), (3, 14)), ((9, 11), (11, 11), (14, 14), (14, 15))),
    24: ((12, 5.75, 3.35), 2, 4, ((10, 11), (10, 14), (11, 15)),
         ((4, 6), (4, 8), (7, 11), (10, 11)), ((18, 4), (18, 7), (14, 11), (12, 11)),
         ((11, 15), (6, 20), (4, 20)), ((12, 15), (15, 15), (19, 19), (19, 20))),
    32: ((16, 7.5, 4.5), 3, 5, ((13, 14), (13, 19), (15, 21)),
         ((5, 8), (5, 11), (8, 14), (13, 14)), ((24, 5), (24, 9), (19, 14), (16, 14)),
         ((14, 20), (7, 27), (5, 27)), ((16, 21), (20, 21), (25, 26), (25, 28))),
    36: ((18, 8.5, 5), 3, 6, ((15, 16), (15, 21), (17, 23)),
         ((5, 9), (5, 12), (9, 16), (15, 16)), ((27, 6), (27, 10), (21, 16), (18, 16)),
         ((16, 22), (8, 30), (5, 30)), ((18, 23), (23, 23), (29, 29), (29, 31))),
    48: ((24, 11.5, 6.75), 4, 8, ((20, 21), (20, 28), (23, 31)),
         ((7, 12), (7, 16), (12, 21), (20, 21)), ((37, 8), (37, 13), (29, 21), (24, 21)),
         ((21, 30), (10, 41), (7, 41)), ((25, 31), (31, 31), (39, 39), (39, 42))),
    64: ((32, 15.75, 9), 6, 10, ((27, 29), (27, 38), (30, 41)),
         ((9, 16), (9, 22), (16, 29), (27, 29)), ((50, 10), (50, 18), (39, 29), (33, 29)),
         ((28, 40), (13, 55), (9, 55)), ((33, 41), (42, 41), (53, 52), (53, 56))),
    128: ((63, 33, 15), 10, 17, ((55, 55), (55, 71), (60, 76)),
          ((22, 34), (22, 43), (34, 55), (55, 55)), ((94, 24), (94, 37), (76, 55), (64, 55)),
          ((57, 74), (29, 102), (21, 102)), ((64, 77), (80, 77), (101, 98), (101, 104))),
}

# Triangle base x, top y, top edge extension, diagonal run, tip height,
# followed by the inclusive horizontal trail rectangles.
PLAY = {
    16: (7, 2, 0, 6, 0, ((2, 5, 4, 6), (1, 9, 4, 10))),
    18: (8, 2, 0, 7, 0, ((3, 5, 5, 6), (1, 10, 5, 11))),
    24: (10, 3, 1, 8, 1, ((5, 6, 7, 7), (2, 11, 7, 12), (4, 16, 7, 17))),
    32: (14, 4, 1, 11, 1, ((7, 8, 10, 10), (3, 14, 10, 16), (6, 20, 10, 22))),
    36: (15, 4, 1, 13, 1, ((8, 9, 11, 11), (3, 16, 11, 18), (6, 23, 11, 25))),
    48: (20, 6, 2, 17, 1, ((10, 12, 15, 15), (4, 21, 15, 24), (8, 30, 15, 33))),
    64: (27, 8, 3, 23, 1, ((13, 16, 20, 20), (5, 28, 20, 32), (10, 40, 20, 44))),
    128: (55, 24, 5, 37, 5, ((30, 38, 43, 45), (18, 59, 43, 66), (26, 80, 43, 87))),
}

# Filmstrip bounds, side rail width, horizontal rail width, perforation x
# inset from each side, perforation width, and the perforations' y ranges.
FILM = {
    16: ((1, 2, 14, 13), 3, 1, 1, 1, ((4, 6), (9, 11))),
    18: ((1, 3, 16, 14), 3, 1, 1, 1, ((5, 7), (10, 12))),
    24: ((2, 4, 21, 19), 4, 2, 1, 2, ((6, 8), (11, 12), (15, 17))),
    32: ((3, 5, 28, 26), 5, 3, 1, 3, ((8, 11), (14, 17), (20, 23))),
    36: ((3, 6, 32, 29), 6, 3, 2, 2, ((9, 12), (16, 19), (23, 26))),
    48: ((4, 8, 43, 39), 8, 4, 2, 4, ((12, 16), (21, 26), (31, 35))),
    64: ((5, 10, 58, 53), 10, 5, 3, 4, ((15, 21), (28, 35), (42, 48))),
    128: ((15, 26, 112, 101), 17, 7, 5, 7, ((34, 45), (58, 69), (82, 93))),
}

# A compact pose composed for the frame's inner aperture at each size.
PERFORMER = {
    16: ((8, 5.5, 1.7), 1, 2, ((7, 8), (7, 10)),
         ((5, 7), (5, 8), (7, 8)), ((8, 8), (10, 8), (10, 10))),
    18: ((9, 6.5, 1.65), 2, 2, ((8, 9), (8, 11)),
         ((5, 8), (6, 9), (8, 9)), ((9, 9), (11, 9), (11, 10))),
    24: ((12, 8.95, 1.95), 2, 3, ((10, 12), (10, 14)),
         ((7, 9), (7, 10), (9, 12), (10, 12)), ((12, 12), (13, 12), (15, 14))),
    32: ((16, 11.75, 2.65), 2, 4, ((14, 16), (14, 19)),
         ((9, 12), (9, 14), (11, 16), (14, 16)), ((16, 16), (18, 16), (21, 19), (21, 21))),
    36: ((18, 13.25, 3), 2, 4, ((16, 18), (16, 22)),
         ((11, 13), (11, 15), (14, 18), (16, 18)), ((18, 18), (20, 18), (24, 22), (24, 24))),
    48: ((24, 17.75, 4), 3, 5, ((21, 24), (21, 30)),
         ((14, 17), (14, 20), (18, 24), (21, 24)), ((24, 24), (27, 24), (32, 29), (32, 31))),
    64: ((32, 22.5, 5.5), 4, 7, ((28, 31), (28, 41)),
         ((18, 22), (18, 25), (24, 31), (28, 31)), ((32, 31), (36, 31), (43, 38), (43, 42))),
    128: ((64, 46, 9), 7, 12, ((57, 60), (57, 80)),
          ((40, 44), (40, 50), (50, 60), (57, 60)), ((63, 60), (70, 60), (82, 72), (82, 79))),
}


def half_up(value):
    return floor(value + 0.5)


class PixelGrid:
    def __init__(self, size):
        self.size = size
        self.image = Image.new("RGBA", (size, size), TRANSPARENT)
        self.draw = ImageDraw.Draw(self.image)

    def rect(self, box, fill=WHITE):
        left, top, right, bottom = box
        if not (0 <= left <= right < self.size and 0 <= top <= bottom < self.size):
            raise ValueError(f"Out-of-bounds rectangle on the {self.size}px grid: {box}")
        self.draw.rectangle(box, fill=fill)

    def path(self, points, width):
        # Path points anchor the upper-left pixel of a square pen.
        for (x, y), (end_x, end_y) in zip(points, points[1:]):
            dx, dy = end_x - x, end_y - y
            if dx and dy and abs(dx) != abs(dy):
                raise ValueError(f"Off-grid path on the {self.size}px grid: {points}")
            step_x = (dx > 0) - (dx < 0)
            step_y = (dy > 0) - (dy < 0)
            for step in range(max(abs(dx), abs(dy)) + 1):
                left, top = x + step_x * step, y + step_y * step
                self.rect((left, top, left + width - 1, top + width - 1))

    def disc(self, cx, cy, radius):
        for y in range(self.size):
            for x in range(self.size):
                if (x + 0.5 - cx) ** 2 + (y + 0.5 - cy) ** 2 <= radius ** 2:
                    self.draw.point((x, y), fill=WHITE)


def draw_pose(grid, recipe):
    head, limb_width, torso_width, torso, *limbs = recipe
    grid.disc(*head)
    grid.path(torso, torso_width)
    for limb in limbs:
        grid.path(limb, limb_width)


def dancer(size):
    grid = PixelGrid(size)
    draw_pose(grid, DANCER[size])
    return grid.image


def play(size):
    grid = PixelGrid(size)
    left, top, extension, run, tip, trails = PLAY[size]
    right = left + extension + run
    bottom = top + 2 * run + tip
    grid.draw.polygon(((left, top), (left + extension, top), (right, top + run),
                       (right, bottom - run), (left + extension, bottom), (left, bottom)),
                      fill=WHITE)
    for trail in trails:
        grid.rect(trail)
    return grid.image


def film(size):
    grid = PixelGrid(size)
    bounds, rail, bar, inset, hole_width, holes = FILM[size]
    left, top, right, bottom = bounds
    grid.rect(bounds)
    grid.rect((left + rail, top + bar, right - rail, bottom - bar), TRANSPARENT)
    for start, end in holes:
        grid.rect((left + inset, start, left + inset + hole_width - 1, end), TRANSPARENT)
        grid.rect((right - inset - hole_width + 1, start, right - inset, end), TRANSPARENT)
    draw_pose(grid, PERFORMER[size])
    return grid.image


CONCEPTS = {
    "A": ("Dance pose", dancer),
    "B": ("Motion playback", play),
    "C": ("Performer on film", film),
}
ACCENTS = ("#E0559F", "#5FB8C4")
TILE_SIDE = {16: 22, 18: 30, 24: 36, 32: 38, 36: 42, 48: 56, 64: 72, 128: 138}
INK = "#F3F5F7"
MUTED = "#B9C3D0"


def tile(icon, accent, zoom):
    side = TILE_SIDE[icon.width]
    sample = Image.new("RGBA", (side, side))
    ImageDraw.Draw(sample).rounded_rectangle(
        (0, 0, side - 1, side - 1), radius=half_up(side * 0.20), fill=accent
    )
    offset = half_up((side - icon.width) / 2)
    sample.alpha_composite(icon, (offset, offset))
    if zoom == 4:
        sample = sample.resize((side * zoom, side * zoom), Image.Resampling.NEAREST)
    return sample


def draw_pair(sheet, icon, x, y, accent):
    side = TILE_SIDE[icon.width]
    for offset, zoom in ((0, 1), (side + 8, 4)):
        sample = tile(icon, accent, zoom)
        sheet.paste(sample, (x + offset, y), sample)


def contact_sheet(glyphs, path):
    margin, gap = 26, 14
    # One row per concept, with the two priority sizes at the left. The 16 and
    # 32 px cells share a column. Both 128 px previews fit side by side.
    columns = ((18,), (24,), (16, 32), (36,), (48,), (64,), (128,))
    widths = tuple(5 * TILE_SIDE[max(sizes)] + 28 for sizes in columns[:-1])
    launcher_width = 5 * TILE_SIDE[128] + 8
    widths += (2 * launcher_width + 36,)
    row_height = 686
    width = 2 * margin + sum(widths) + gap * (len(columns) - 1)
    sheet = Image.new("RGB", (width, 99 + len(CONCEPTS) * row_height), "#14191F")
    draw = ImageDraw.Draw(sheet)
    title = ImageFont.load_default(size=34)
    heading = ImageFont.load_default(size=25)
    label = ImageFont.load_default(size=17)
    priority = ImageFont.load_default(size=21)
    detail = ImageFont.load_default(size=14)
    draw.text((margin, 16), "Motion Studio", font=title, fill=INK)
    draw.text((margin, 60), "Native size and 4x nearest-neighbor on pink and teal", font=label, fill=MUTED)

    for index, (concept, (name, _)) in enumerate(CONCEPTS.items()):
        top = 94 + index * row_height
        draw.line((margin, top, width - margin, top), fill="#3A4553")
        draw.text((margin, top + 13), f"{concept}  {name}", font=heading, fill=INK)
        x = margin
        for sizes, column_width in zip(columns, widths):
            y = top + 53
            for size in sizes:
                icon = glyphs[concept, size]
                side = TILE_SIDE[size]
                if size in (18, 24):
                    draw.rounded_rectangle((x, y, x + column_width - 1, y + 8 * side + 82),
                                           radius=10, fill="#252F3C", outline="#485568")
                    draw.text((x + 10, y + 32), "Window header", font=detail, fill=MUTED)
                draw.text((x + 10, y + 7), f"{size} px" + (" launcher" if size == 128 else ""),
                          font=priority if size in (18, 24) else label, fill=INK)
                sample_y = y + (58 if size in (18, 24) else 35)
                for color_index, accent in enumerate(ACCENTS):
                    sample_x = x + 10
                    if size == 128:
                        sample_x += color_index * (launcher_width + 16)
                    sample_top = sample_y if size == 128 else sample_y + color_index * (4 * side + 10)
                    draw_pair(sheet, icon, sample_x, sample_top, accent)
                y = sample_y + 8 * side + 22
            x += column_width + gap

    sheet.save(path)


def main():
    out = Path(__file__).resolve().parent
    glyphs = {}
    for concept, (_, draw_glyph) in CONCEPTS.items():
        for size in SIZES:
            icon = draw_glyph(size)
            glyphs[concept, size] = icon
            suffix = "icon" if size == 128 else str(size)
            icon.save(out / f"{concept}-{suffix}.png")
    contact_sheet(glyphs, out / "preview-v2.png")


if __name__ == "__main__":
    main()
