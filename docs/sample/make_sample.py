"""Builds docs/sample/Annual-Review.pdf: the fictional sample document used for README screenshots.

    python3 docs/sample/make_sample.py

Everything is drawn with vector shapes (no external images or fonts), so the output is reproducible and the content
is entirely made up.
"""
import math
import os
import random

from reportlab.lib.colors import HexColor, white
from reportlab.lib.pagesizes import A4
from reportlab.pdfgen import canvas

W, H = A4
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "Annual-Review.pdf")

INK = HexColor("#1B2333")
MUTED = HexColor("#5B6475")
LINE = HexColor("#E3E6EC")
CORAL = HexColor("#F2545B")
TEAL = HexColor("#1AA39A")
BLUE = HexColor("#2F6FED")
SUN = HexColor("#F6B93B")
NIGHT = HexColor("#14203A")

random.seed(7)

LOREM = (
    "Harbour & Pine is a small design studio working with schools, makers and local councils. This year we doubled "
    "the number of community projects, opened a second workshop by the river and shipped our first open toolkit. "
    "The pages that follow summarise what we made, what it cost and what we learned along the way."
)


def para(c, text, x, y, width, size=10.5, leading=15.5, color=MUTED, font="Helvetica"):
    c.setFont(font, size)
    c.setFillColor(color)
    words, line = text.split(), ""
    for w in words:
        trial = (line + " " + w).strip()
        if c.stringWidth(trial, font, size) > width:
            c.drawString(x, y, line)
            y -= leading
            line = w
        else:
            line = trial
    if line:
        c.drawString(x, y, line)
        y -= leading
    return y


def landscape(c, x, y, w, h, sky_top, sky_bottom, hills):
    """A simple layered landscape illustration."""
    steps = 40
    for i in range(steps):
        t = i / (steps - 1)
        r1, g1, b1 = HexColor(sky_top).rgb()
        r2, g2, b2 = HexColor(sky_bottom).rgb()
        c.setFillColorRGB(r1 + (r2 - r1) * t, g1 + (g2 - g1) * t, b1 + (b2 - b1) * t)
        c.rect(x, y + h - (i + 1) * h / steps, w, h / steps + 0.6, stroke=0, fill=1)
    c.setFillColor(HexColor("#FFF4D6"))
    c.circle(x + w * 0.72, y + h * 0.68, h * 0.11, stroke=0, fill=1)
    for k, (colour, base, amp, freq) in enumerate(hills):
        c.setFillColor(HexColor(colour))
        p = c.beginPath()
        p.moveTo(x, y)
        for s in range(0, 101):
            px = x + w * s / 100
            py = y + h * base + h * amp * math.sin(s / 100 * math.pi * freq + k * 1.3)
            p.lineTo(px, py)
        p.lineTo(x + w, y)
        p.close()
        c.drawPath(p, stroke=0, fill=1)
    # pines
    for i in range(14):
        px = x + w * (0.05 + 0.065 * i) + random.uniform(-6, 6)
        ph = h * random.uniform(0.12, 0.2)
        base = y + h * 0.16
        c.setFillColor(HexColor("#0F3B36"))
        p = c.beginPath()
        p.moveTo(px - ph * 0.22, base)
        p.lineTo(px, base + ph)
        p.lineTo(px + ph * 0.22, base)
        p.close()
        c.drawPath(p, stroke=0, fill=1)


def header(c, n, title):
    c.setFillColor(CORAL)
    c.rect(48, H - 62, 26, 4, stroke=0, fill=1)
    c.setFont("Helvetica-Bold", 9)
    c.setFillColor(MUTED)
    c.drawString(82, H - 64, "HARBOUR & PINE  ·  ANNUAL REVIEW 2026")
    c.drawRightString(W - 48, H - 64, f"{n:02d}")
    c.setFont("Helvetica-Bold", 26)
    c.setFillColor(INK)
    c.drawString(48, H - 112, title)


def footer(c):
    c.setStrokeColor(LINE)
    c.line(48, 52, W - 48, 52)
    c.setFont("Helvetica", 8)
    c.setFillColor(MUTED)
    c.drawString(48, 38, "Sample document for PDF Studio screenshots. All names and figures are fictional.")


def cover(c):
    c.setFillColor(NIGHT)
    c.rect(0, 0, W, H, stroke=0, fill=1)
    landscape(c, 0, H * 0.36, W, H * 0.64, "#14203A", "#F28A6B",
              [("#2B3F5C", 0.42, 0.05, 2.2), ("#1E6B66", 0.30, 0.06, 3.1), ("#134A46", 0.18, 0.04, 1.7)])
    c.setFillColor(NIGHT)
    c.rect(0, 0, W, H * 0.36, stroke=0, fill=1)
    c.setFillColor(CORAL)
    c.rect(48, H * 0.36 - 60, 40, 5, stroke=0, fill=1)
    c.setFillColor(white)
    c.setFont("Helvetica-Bold", 44)
    c.drawString(48, H * 0.36 - 112, "Annual Review")
    c.setFont("Helvetica", 44)
    c.setFillColor(HexColor("#F7C6B5"))
    c.drawString(48, H * 0.36 - 160, "2026")
    c.setFont("Helvetica", 12)
    c.setFillColor(HexColor("#C9D2E3"))
    c.drawString(48, 70, "Harbour & Pine Studio  ·  Design for communities")


def overview(c):
    header(c, 2, "A year of making things together")
    y = para(c, LOREM, 48, H - 150, W - 96, size=12, leading=19, color=INK)
    y -= 18
    stats = [("48", "community projects", CORAL), ("12k", "people reached", TEAL), ("3", "new workshops", BLUE),
             ("96%", "would return", SUN)]
    bw = (W - 96 - 3 * 14) / 4
    for i, (big, small, col) in enumerate(stats):
        x = 48 + i * (bw + 14)
        c.setFillColor(HexColor("#F6F7FA"))
        c.roundRect(x, y - 92, bw, 92, 10, stroke=0, fill=1)
        c.setFillColor(col)
        c.rect(x + 14, y - 22, 18, 3, stroke=0, fill=1)
        c.setFont("Helvetica-Bold", 28)
        c.setFillColor(INK)
        c.drawString(x + 14, y - 58, big)
        c.setFont("Helvetica", 9.5)
        c.setFillColor(MUTED)
        c.drawString(x + 14, y - 76, small)
    y -= 130
    landscape(c, 48, y - 230, W - 96, 230, "#BFE3F2", "#FCE9D9",
              [("#9CCFC2", 0.40, 0.06, 2.5), ("#4FA89B", 0.28, 0.05, 3.3), ("#1E6B66", 0.15, 0.04, 2.0)])
    c.setFont("Helvetica-Oblique", 9)
    c.setFillColor(MUTED)
    c.drawString(48, y - 248, "The new riverside workshop opened in April.")
    col_y = y - 280
    para(c, "Most of our growth came from repeat partners. Schools asked for longer residencies, and two councils "
            "commissioned wayfinding for parks we had first visited as volunteers. We kept the team small and "
            "spent the difference on materials, training and paying collaborators on time.",
         48, col_y, (W - 110) / 2)
    para(c, "Next year we want to publish everything we build under an open licence, run a monthly open-workshop "
            "evening and halve the time between a first conversation and a working prototype.",
         W / 2 + 7, col_y, (W - 110) / 2)
    footer(c)


def chart(c):
    header(c, 3, "Where the money went")
    para(c, "Spending by quarter, in thousands. Materials rose with the second workshop; travel fell as more work "
            "moved close to home.", 48, H - 145, W - 96, size=11, leading=17, color=INK)
    x0, y0, cw, ch = 70, H - 470, W - 140, 260
    c.setStrokeColor(LINE)
    c.setFont("Helvetica", 8)
    c.setFillColor(MUTED)
    for g in range(0, 6):
        gy = y0 + ch * g / 5
        c.line(x0, gy, x0 + cw, gy)
        c.drawRightString(x0 - 8, gy - 3, f"{g * 20}")
    data = {"Q1": (28, 18, 12), "Q2": (36, 16, 14), "Q3": (52, 14, 15), "Q4": (61, 12, 17)}
    cols = (CORAL, TEAL, BLUE)
    gw = cw / len(data)
    for i, (q, vals) in enumerate(data.items()):
        bx = x0 + i * gw + gw * 0.18
        bw = gw * 0.64 / 3
        for k, v in enumerate(vals):
            c.setFillColor(cols[k])
            c.roundRect(bx + k * bw + 2, y0, bw - 4, ch * v / 100, 3, stroke=0, fill=1)
        c.setFillColor(INK)
        c.setFont("Helvetica-Bold", 10)
        c.drawCentredString(x0 + i * gw + gw / 2, y0 - 18, q)
    lx = x0
    for name, col in zip(("Materials", "Travel", "Software"), cols):
        c.setFillColor(col)
        c.roundRect(lx, y0 - 50, 10, 10, 2, stroke=0, fill=1)
        c.setFillColor(MUTED)
        c.setFont("Helvetica", 9.5)
        c.drawString(lx + 16, y0 - 49, name)
        lx += 100
    # table
    ty = y0 - 100
    rows = [("Category", "2025", "2026", "Change"), ("Materials", "121k", "177k", "+46%"),
            ("Travel", "74k", "60k", "-19%"), ("Software", "51k", "58k", "+14%"), ("Total", "246k", "295k", "+20%")]
    colx = (48, 300, 390, 480)
    for r, row in enumerate(rows):
        if r == 0:
            c.setFillColor(HexColor("#F6F7FA"))
            c.rect(48, ty - 8, W - 96, 26, stroke=0, fill=1)
        for k, cell in enumerate(row):
            c.setFont("Helvetica-Bold" if r in (0, len(rows) - 1) else "Helvetica", 10)
            c.setFillColor(INK if r else MUTED)
            c.drawString(colx[k] + 8, ty, cell)
        c.setStrokeColor(LINE)
        c.line(48, ty - 9, W - 48, ty - 9)
        ty -= 30
    footer(c)


def projects(c):
    header(c, 4, "Selected projects")
    items = [
        ("Riverside wayfinding", "Signs, maps and benches for a two-mile riverside path.", TEAL),
        ("Tiny libraries", "Twenty weatherproof book boxes built with primary schools.", CORAL),
        ("Open toolkit", "Templates and guides for community groups, free to reuse.", BLUE),
        ("Night market", "Lighting and stalls for a monthly evening market.", SUN),
    ]
    cw = (W - 96 - 16) / 2
    for i, (title, text, col) in enumerate(items):
        cx = 48 + (i % 2) * (cw + 16)
        cy = H - 150 - (i // 2) * 300
        c.setFillColor(HexColor("#F6F7FA"))
        c.roundRect(cx, cy - 280, cw, 280, 12, stroke=0, fill=1)
        c.saveState()
        p = c.beginPath()
        p.roundRect(cx, cy - 170, cw, 170, 12)
        c.clipPath(p, stroke=0, fill=0)
        r, g, b = col.rgb()
        landscape(c, cx, cy - 170, cw, 170, "#%02X%02X%02X" % (int(255 - (255 - r * 255) * 0.25),
                                                               int(255 - (255 - g * 255) * 0.25),
                                                               int(255 - (255 - b * 255) * 0.25)),
                  "#FFF6EC", [("#BFD8D2", 0.42, 0.06, 2 + i), ("#6FB3A8", 0.28, 0.05, 3 + i), ("#2A7A72", 0.16, 0.04, 1.5 + i)])
        c.restoreState()
        c.setFillColor(col)
        c.rect(cx + 16, cy - 192, 18, 3, stroke=0, fill=1)
        c.setFont("Helvetica-Bold", 14)
        c.setFillColor(INK)
        c.drawString(cx + 16, cy - 214, title)
        para(c, text, cx + 16, cy - 234, cw - 32, size=10, leading=14.5)
    footer(c)


def closing(c):
    header(c, 5, "Thank you")
    y = para(c, "To every teacher, volunteer and neighbour who lent a hand, a van or an opinion: thank you. None of "
                "this works without you.", 48, H - 150, W - 96, size=13, leading=20, color=INK)
    c.setFillColor(HexColor("#F6F7FA"))
    c.roundRect(48, y - 160, W - 96, 140, 12, stroke=0, fill=1)
    c.setFillColor(CORAL)
    c.rect(68, y - 48, 26, 4, stroke=0, fill=1)
    c.setFont("Helvetica-Bold", 16)
    c.setFillColor(INK)
    c.drawString(68, y - 72, "Get in touch")
    para(c, "hello@harbourandpine.example  ·  Workshop open Thursdays 4–8pm", 68, y - 96, W - 140, size=11)
    landscape(c, 0, 60, W, 300, "#FCE9D9", "#FFFFFF",
              [("#D6EAE5", 0.45, 0.05, 2.0), ("#9CCFC2", 0.32, 0.05, 3.0), ("#4FA89B", 0.18, 0.04, 2.4)])
    footer(c)


def main():
    c = canvas.Canvas(OUT, pagesize=A4)
    c.setTitle("Annual Review 2026")
    c.setAuthor("Harbour & Pine Studio (fictional)")
    c.setSubject("Sample document for PDF Studio screenshots")
    for page in (cover, overview, chart, projects, closing):
        page(c)
        c.showPage()
    c.save()
    print(OUT)


if __name__ == "__main__":
    main()
