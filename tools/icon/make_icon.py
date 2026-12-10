"""Draws the NyxRepair icon and writes every asset made from it.

    pip install cairocffi pillow
    python tools/icon/make_icon.py            # writes the app icon, logos and the README image
    python tools/icon/make_icon.py sheet.png  # also writes a preview sheet on dark and light

The icon is a wrench whose head is a crescent moon, with a star in the crescent, on the
same night gradient the app uses for its accent.
"""

import io
import math
import pathlib
import struct
import sys

import cairocffi as cairo
from PIL import Image, ImageFilter

ROOT = pathlib.Path(__file__).resolve().parents[2]
ASSETS = ROOT / "src" / "NyxRepair.App" / "Assets"
DOCS_IMAGES = ROOT / "docs" / "images"
ICO_SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]

# Brand gradient, kept in step with BrandBrush in App.axaml.
NIGHT = [(0.0, 0x2B1D86), (0.5, 0x5233D6), (1.0, 0x9A7BFF)]


def rgb(value):
    return ((value >> 16) & 0xFF) / 255, ((value >> 8) & 0xFF) / 255, (value & 0xFF) / 255


def squircle(ctx, x, y, w, h, r):
    ctx.new_sub_path()
    ctx.arc(x + w - r, y + r, r, -math.pi / 2, 0)
    ctx.arc(x + w - r, y + h - r, r, 0, math.pi / 2)
    ctx.arc(x + r, y + h - r, r, math.pi / 2, math.pi)
    ctx.arc(x + r, y + r, r, math.pi, 3 * math.pi / 2)
    ctx.close_path()


def sparkle(ctx, cx, cy, r, inner=0.26):
    # Four points joined by curves pulled towards the centre, so the sides pinch in.
    points = [
        (cx + r * math.cos(-math.pi / 2 + i * math.pi / 2), cy + r * math.sin(-math.pi / 2 + i * math.pi / 2))
        for i in range(4)
    ]
    ctx.move_to(*points[0])
    for i in range(4):
        p0, p1 = points[i], points[(i + 1) % 4]
        ctx.curve_to(
            cx + (p0[0] - cx) * inner, cy + (p0[1] - cy) * inner,
            cx + (p1[0] - cx) * inner, cy + (p1[1] - cy) * inner,
            p1[0], p1[1],
        )
    ctx.close_path()


def to_pil(surface):
    surface.flush()
    w, h = surface.get_width(), surface.get_height()
    # Cairo stores premultiplied BGRA; "BGRa" makes Pillow undo the premultiply.
    return Image.frombuffer("RGBA", (w, h), bytes(surface.get_data()), "raw", "BGRa", 0, 1).copy()


def layer(size):
    surface = cairo.ImageSurface(cairo.FORMAT_ARGB32, size, size)
    ctx = cairo.Context(surface)
    # Everything is drawn on a 256 unit grid and scaled, so the sizes stay in proportion.
    ctx.scale(size / 256.0, size / 256.0)
    return surface, ctx


def background(size):
    surface, ctx = layer(size)
    # Small icons get a thinner margin, or the tile looks shrunk next to other apps.
    pad = 8 if size > 32 else 3
    squircle(ctx, pad, pad, 256 - 2 * pad, 256 - 2 * pad, 62)
    gradient = cairo.LinearGradient(pad, pad, 256 - pad, 256 - pad)
    for offset, colour in NIGHT:
        gradient.add_color_stop_rgb(offset, *rgb(colour))
    ctx.set_source(gradient)
    ctx.fill_preserve()
    highlight = cairo.LinearGradient(0, pad, 0, 140)
    highlight.add_color_stop_rgba(0, 1, 1, 1, 0.12)
    highlight.add_color_stop_rgba(1, 1, 1, 1, 0.0)
    ctx.set_source(highlight)
    ctx.fill()
    return surface


def wrench(size, small):
    # Drawn as one white shape and then cut, so the bite takes a piece of the head only.
    surface, ctx = layer(size)
    # At 24 px and below the bite is opened up, or the crescent fills in and reads as a blob.
    hx, hy, hr = (150, 106, 64) if small else (154, 102, 58)
    ctx.set_source_rgb(1, 1, 1)
    ctx.arc(hx, hy, hr, 0, 2 * math.pi)
    ctx.fill()
    ctx.set_line_cap(cairo.LINE_CAP_ROUND)
    ctx.set_line_width(52 if small else 44)
    ctx.move_to(hx - 10, hy + 10)
    ctx.line_to(76, 180)
    ctx.stroke()
    ctx.set_operator(cairo.OPERATOR_CLEAR)
    bite = 42 if small else 37
    ctx.arc(hx + bite, hy - bite, 56 if small else 48, 0, 2 * math.pi)
    ctx.fill()
    if not small:
        ctx.arc(76, 180, 9, 0, 2 * math.pi)
        ctx.fill()
    return surface


def stars(size, small):
    surface, ctx = layer(size)
    # At 16 px the star is a couple of pixels that only muddy the crescent.
    if size > 16:
        ctx.set_source_rgb(1, 0.92, 0.70)
        sparkle(ctx, 198, 58, 26 if small else 22)
        ctx.fill()
    if size >= 48:
        ctx.set_source_rgba(1, 1, 1, 0.8)
        sparkle(ctx, 68, 76, 13)
        ctx.fill()
        ctx.arc(104, 46, 5, 0, 2 * math.pi)
        ctx.fill()
    return surface


def draw(size):
    small = size <= 24
    image = to_pil(background(size))
    shape = to_pil(wrench(size, small))
    if size >= 48:
        # A soft shadow lifts the wrench off the tile. Below 48 px it only blurs the edge.
        alpha = shape.getchannel("A").filter(ImageFilter.GaussianBlur(size * 0.025))
        shadow = Image.new("RGBA", (size, size), (16, 8, 60, 0))
        shadow.putalpha(alpha.point(lambda a: int(a * 0.55)))
        shifted = Image.new("RGBA", (size, size), (0, 0, 0, 0))
        shifted.paste(shadow, (0, max(1, int(size * 0.02))))
        tile_alpha = image.getchannel("A")
        image = Image.alpha_composite(image, shifted)
        # Keeps the shadow inside the tile instead of spilling past its rounded corners.
        image.putalpha(tile_alpha)
    image = Image.alpha_composite(image, shape)
    return Image.alpha_composite(image, to_pil(stars(size, small)))


def bmp_frame(image):
    # Small frames are stored as 32-bit DIBs rather than PNG: some older shell code paths and
    # resource tools only read DIB frames, and at these sizes PNG saves almost nothing.
    w, h = image.size
    header = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0, 0, 0, 0, 0, 0)
    rows = []
    for y in range(h - 1, -1, -1):
        row = bytearray()
        for x in range(w):
            r, g, b, a = image.getpixel((x, y))
            row += bytes((b, g, r, a))
        rows.append(bytes(row))
    # The AND mask is still required by the format; all zeros leaves transparency to the alpha.
    mask_stride = ((w + 31) // 32) * 4
    return header + b"".join(rows) + bytes(mask_stride * h)


def write_ico(path, sizes):
    frames = []
    for size in sizes:
        image = draw(size)
        if size >= 64:
            buffer = io.BytesIO()
            image.save(buffer, "PNG")
            frames.append((size, buffer.getvalue()))
        else:
            frames.append((size, bmp_frame(image)))
    offset = 6 + 16 * len(frames)
    entries, data = b"", b""
    for size, blob in frames:
        # 0 means 256 in the one-byte width and height fields.
        dim = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(blob), offset + len(data))
        data += blob
    path.write_bytes(struct.pack("<HHH", 0, 1, len(frames)) + entries + data)


def preview_sheet(path):
    width = 420
    sheet = Image.new("RGBA", (2 * width, 300), (30, 30, 36, 255))
    sheet.paste(Image.new("RGBA", (width, 300), (242, 242, 247, 255)), (width, 0))
    for base in (0, width):
        x = base + 10
        for size in (256, 64, 32, 16):
            sheet.alpha_composite(draw(size), (x, 22))
            x += size + 12
    sheet.save(path)


def main():
    ASSETS.mkdir(parents=True, exist_ok=True)
    DOCS_IMAGES.mkdir(parents=True, exist_ok=True)
    write_ico(ASSETS / "nyxrepair.ico", ICO_SIZES)
    draw(256).save(ASSETS / "logo-256.png")
    draw(512).save(DOCS_IMAGES / "icon.png")
    if len(sys.argv) > 1:
        preview_sheet(sys.argv[1])
    print(f"wrote {ASSETS} and {DOCS_IMAGES}")


if __name__ == "__main__":
    main()
