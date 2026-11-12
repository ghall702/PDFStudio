"""Builds tests/assets/flat_form.pdf: a typical printed (non-interactive) form made with ReportLab.
Labels with underscore lines, stroked boxes for longer answers and small squares for check boxes."""
import os
from reportlab.lib.pagesizes import A4
from reportlab.pdfgen import canvas

out = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "flat_form.pdf")
c = canvas.Canvas(out, pagesize=A4)
w, h = A4
c.setFont("Helvetica-Bold", 18); c.drawString(56, h - 70, "Membership Application")
c.setFont("Helvetica", 11)
c.drawString(56, h - 120, "Full name: ________________________________")
c.drawString(56, h - 150, "Email: ____________________________________")
c.drawString(56, h - 180, "Phone: ______________________")
c.drawString(56, h - 220, "Address")
c.rect(56, h - 300, 360, 70, stroke=1, fill=0)
c.rect(56, h - 340, 12, 12, stroke=1, fill=0); c.drawString(76, h - 338, "I agree to the terms")
c.rect(56, h - 365, 12, 12, stroke=1, fill=0); c.drawString(76, h - 363, "Send me the newsletter")
c.drawString(56, h - 410, "Signature: ______________________   Date: ____________")
c.showPage(); c.save()
print(out)
