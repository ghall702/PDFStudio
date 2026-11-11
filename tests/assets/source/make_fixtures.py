"""Builds the test PDFs from real producers (run on a machine with LibreOffice; outputs are committed).
  word_export.pdf  - python-docx document converted by LibreOffice (Word-style: subset-embedded TrueType fonts,
                     JPEG photo, transparent PNG, two pages)
  reportlab.pdf    - ReportLab, non-embedded Helvetica/Times, JPEG image, 3 pages
"""
import os, subprocess, sys, math, random
from PIL import Image, ImageDraw
here = os.path.dirname(os.path.abspath(__file__)); out = os.path.dirname(here)
random.seed(4)
# A "photograph": smooth gradients + noise (JPEG-friendly), and a transparent PNG logo.
w, h = 1200, 800
img = Image.new("RGB", (w, h))
px = img.load()
for y in range(h):
    for x in range(w):
        r = int(120 + 80 * math.sin(x / 90) + random.randint(-12, 12))
        g = int(150 + 60 * math.cos(y / 70) + random.randint(-12, 12))
        b = int(90 + 50 * math.sin((x + y) / 130) + random.randint(-12, 12))
        px[x, y] = (max(0, min(255, r)), max(0, min(255, g)), max(0, min(255, b)))
img.save(os.path.join(here, "photo.jpg"), quality=88)
logo = Image.new("RGBA", (400, 400), (0, 0, 0, 0))
d = ImageDraw.Draw(logo); d.ellipse((20, 20, 380, 380), fill=(220, 40, 60, 255)); d.ellipse((120, 120, 280, 280), fill=(0, 0, 0, 0))
logo.save(os.path.join(here, "logo.png"))
red = Image.new("RGB", (300, 200), (200, 30, 30)); red.save(os.path.join(here, "replacement.jpg"), quality=90)

import docx
from docx.shared import Inches, Pt
doc = docx.Document()
doc.add_heading("Mud Kitchen Cooking", level=1)
doc.add_paragraph("Overview").runs[0].bold = True
doc.add_paragraph("Children create their own meals using mud, water, and natural materials. It is messy, imaginative "
                  "role play where they mix, stir, pretend to cook, and often act out cafes or families. Expect lots of "
                  "language, collaboration, and chaos in a good way.")
doc.add_picture(os.path.join(here, "photo.jpg"), width=Inches(4))
doc.add_paragraph("What you need")
for t in ["Old pots, pans, bowls, spoons, ladles", "Plastic cups, plates, trays", "Water source (bucket or tap)"]:
    doc.add_paragraph(t, style="List Bullet")
doc.add_page_break()
doc.add_heading("Stick Den Building", level=1)
doc.add_paragraph("Children work together to build small shelters using sticks and natural materials.")
doc.add_picture(os.path.join(here, "logo.png"), width=Inches(1.5))
doc.save(os.path.join(here, "word_export.docx"))
subprocess.run(["soffice", "--headless", "--convert-to", "pdf", "--outdir", out, os.path.join(here, "word_export.docx")], check=True)

from reportlab.pdfgen import canvas
from reportlab.lib.pagesizes import A4
c = canvas.Canvas(os.path.join(out, "reportlab.pdf"), pagesize=A4)
for p in range(3):
    c.setFont("Helvetica-Bold", 20); c.drawString(72, 770, f"Page {p+1} heading")
    c.setFont("Times-Roman", 12)
    y = 740
    for line in ["The quick brown fox jumps over the lazy dog.", "Attendance was recorded every Wednesday.", "Pack a coat."]:
        c.drawString(72, y, line); y -= 16
    if p == 0: c.drawImage(os.path.join(here, "photo.jpg"), 72, 420, width=300, height=200)
    c.showPage()
c.save()
print("ok")
