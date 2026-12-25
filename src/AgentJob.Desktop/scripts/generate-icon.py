"""Generates the AgentJob desktop icon (assets/icon.ico and assets/icon.png)."""

from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "assets"
SCALE = 4
SIZE = 256 * SCALE


def rounded_rect(draw, box, radius, fill):
    draw.rounded_rectangle(box, radius=radius, fill=fill)


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    image = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    draw = ImageDraw.Draw(image)

    pad = int(SIZE * 0.055)
    rounded_rect(draw, (pad, pad, SIZE - pad, SIZE - pad), int(SIZE * 0.22), (15, 23, 37, 255))

    cx = cy = SIZE // 2
    line = (233, 238, 247, 255)
    muted = (143, 155, 176, 255)
    signal = (244, 211, 94, 255)
    cobalt = (74, 108, 247, 255)

    # Radar rings and crosshair.
    for radius, color, width in [
        (0.33, cobalt, 0.028),
        (0.23, muted, 0.022),
        (0.12, line, 0.025),
    ]:
        r = int(SIZE * radius)
        w = max(2, int(SIZE * width))
        draw.ellipse((cx - r, cy - r, cx + r, cy + r), outline=color, width=w)

    cross_len = int(SIZE * 0.38)
    cross_w = max(2, int(SIZE * 0.022))
    draw.line((cx - cross_len, cy, cx + cross_len, cy), fill=line, width=cross_w)
    draw.line((cx, cy - cross_len, cx, cy + cross_len), fill=line, width=cross_w)

    # Sweep wedge.
    sweep = int(SIZE * 0.16)
    draw.pieslice((cx - sweep, cy - sweep, cx + sweep, cy + sweep), -115, -30, fill=cobalt)

    # Signal dot in the centre.
    dot = int(SIZE * 0.068)
    draw.ellipse((cx - dot, cy - dot, cx + dot, cy + dot), fill=signal)

    icon = image.resize((256, 256), Image.Resampling.LANCZOS)
    icon.save(OUT / "icon.png")
    icon.save(
        OUT / "icon.ico",
        sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)],
    )
    print(f"Icon written to {OUT / 'icon.ico'}")


if __name__ == "__main__":
    main()
