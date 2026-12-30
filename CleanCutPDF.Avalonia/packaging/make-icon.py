"""Draws the app icon (src/CleanCutPDF.App/Assets/favicon.ico): a pink SPLIT HERE sheet between two pages.
Needs Pillow. Run it only to change the icon; the .ico is in the repository.

    .venv/Scripts/python.exe CleanCutPDF.Avalonia/packaging/make-icon.py
"""
from pathlib import Path

from PIL import Image, ImageDraw

BLUE_TOP, BLUE_BOTTOM = (70, 146, 212), (36, 104, 159)
PAPER, PINK, INK = (255, 253, 250), (231, 84, 128), (152, 137, 118)
SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
CANVAS = 2048  # Drawn large, then scaled down for smooth edges.


def draw(size: int) -> Image.Image:
    unit = CANVAS / 100
    fade = Image.new("RGB", (1, CANVAS))
    for y in range(CANVAS):
        fade.putpixel((0, y), tuple(round(a + (b - a) * y / CANVAS) for a, b in zip(BLUE_TOP, BLUE_BOTTOM)))
    shape = Image.new("L", (CANVAS, CANVAS), 0)
    ImageDraw.Draw(shape).rounded_rectangle((0, 0, CANVAS - 1, CANVAS - 1), radius=CANVAS * 0.22, fill=255)
    icon = Image.new("RGBA", (CANVAS, CANVAS), (0, 0, 0, 0))
    icon.paste(fade.resize((CANVAS, CANVAS)), (0, 0), shape)
    pen = ImageDraw.Draw(icon)

    def sheet(x1, y1, x2, y2, color, radius):
        pen.rounded_rectangle((x1 * unit, y1 * unit, x2 * unit, y2 * unit), radius=radius * unit, fill=color)

    # Back to front; a blue edge keeps the sheets apart.
    sheet(16, 15, 62, 63, PAPER, 4)
    sheet(27, 26, 73, 74, (53, 125, 186), 5)
    sheet(29, 28, 71, 72, PINK, 4)
    sheet(38, 37, 84, 87, (48, 117, 176), 5)
    sheet(40, 39, 84, 87, PAPER, 4)

    # Lines of text: fewer and thicker where there is little room.
    small = size <= 24
    for right, y in [(76, 54), (76, 70)] if small else [(76, 50), (76, 61), (64, 72)]:
        sheet(48, y, right, y + (7 if small else 5), INK, 2)

    return icon.resize((size, size), Image.Resampling.LANCZOS)


if __name__ == "__main__":
    target = Path(__file__).resolve().parent.parent / "src/CleanCutPDF.App/Assets/favicon.ico"
    images = [draw(size) for size in SIZES]
    images[-1].save(target, "ICO", sizes=[(size, size) for size in SIZES], append_images=images[:-1], bitmap_format="bmp")
    print(target)
