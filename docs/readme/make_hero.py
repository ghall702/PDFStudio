"""Builds docs/readme/hero.png, the README banner, from the app screenshots in docs/screenshots.

    python3 docs/readme/make_hero.py

Needs Pillow and the Inter font (falls back to DejaVu Sans).
"""
import os

from PIL import Image, ImageDraw, ImageFilter, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SHOTS = os.path.join(ROOT, "docs", "screenshots")
ICON = os.path.join(ROOT, "src", "PdfStudio.App", "Assets", "AppIcon.png")
OUT = os.path.join(ROOT, "docs", "readme", "hero.png")

W, H = 2400, 1260  # 2x for sharp rendering on high-DPI screens


def font(weight, size):
    for path in (f"/usr/share/fonts/opentype/inter/Inter-{weight}.otf",
                 f"/usr/share/fonts/opentype/inter/InterDisplay-{weight}.otf",
                 "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf" if weight != "Regular"
                 else "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"):
        if os.path.exists(path):
            return ImageFont.truetype(path, size)
    return ImageFont.load_default()


def gradient(w, h, top, bottom):
    g = Image.new("RGB", (w, h))
    d = ImageDraw.Draw(g)
    for y in range(h):
        t = y / (h - 1)
        d.line([(0, y), (w, y)], fill=tuple(int(a + (b - a) * t) for a, b in zip(top, bottom)))
    return g


def rounded(img, radius):
    mask = Image.new("L", img.size, 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, img.width - 1, img.height - 1], radius, fill=255)
    out = img.convert("RGBA")
    out.putalpha(mask)
    return out


def window(path, width, radius=22):
    shot = Image.open(path).convert("RGB")
    shot = shot.resize((width, int(shot.height * width / shot.width)), Image.LANCZOS)
    return rounded(shot, radius)


def paste_with_shadow(canvas, img, xy, blur=40, offset=(0, 26), opacity=110):
    shadow = Image.new("RGBA", (img.width + blur * 4, img.height + blur * 4), (0, 0, 0, 0))
    alpha = img.split()[3].point(lambda a: a * opacity // 255)
    shadow.paste((10, 14, 30, 255), (blur * 2, blur * 2), alpha)
    shadow = shadow.filter(ImageFilter.GaussianBlur(blur))
    canvas.alpha_composite(shadow, (xy[0] - blur * 2 + offset[0], xy[1] - blur * 2 + offset[1]))
    canvas.alpha_composite(img, xy)


def main():
    bg = gradient(W, H, (20, 27, 48), (38, 30, 58)).convert("RGBA")
    # soft colour glows
    glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.ellipse([W * 0.55, -H * 0.35, W * 1.25, H * 0.75], fill=(242, 84, 91, 120))
    gd.ellipse([-W * 0.25, H * 0.45, W * 0.45, H * 1.4], fill=(47, 111, 237, 90))
    bg.alpha_composite(glow.filter(ImageFilter.GaussianBlur(220)))

    # text block
    d = ImageDraw.Draw(bg)
    icon = Image.open(ICON).convert("RGBA").resize((132, 132), Image.LANCZOS)
    bg.alpha_composite(icon, (120, 150))
    d.text((120, 320), "PDF Studio", font=font("Bold", 112), fill=(255, 255, 255))
    d.text((124, 460), "for Windows", font=font("Medium", 56), fill=(247, 168, 160))
    body = font("Regular", 38)
    lines = ["A fast, native PDF editor.", "View, edit, organise, convert,", "sign and compress — on your PC."]
    for i, line in enumerate(lines):
        d.text((124, 580 + i * 56), line, font=body, fill=(201, 210, 227))
    # pill
    pill = font("SemiBold", 30)
    label = "Free download  ·  Windows 10 & 11"
    tw = d.textlength(label, font=pill)
    d.rounded_rectangle([120, 800, 120 + tw + 64, 868], 34, fill=(242, 84, 91))
    d.text((152, 816), label, font=pill, fill=(255, 255, 255))

    # windows
    back = window(os.path.join(SHOTS, "05-i-love-tools.png"), 1180)
    front = window(os.path.join(SHOTS, "02-document.png"), 1180)
    paste_with_shadow(bg, back, (1100, 110))
    paste_with_shadow(bg, front, (900, 420))

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    bg.convert("RGB").save(OUT, optimize=True)
    print(OUT)


if __name__ == "__main__":
    main()
