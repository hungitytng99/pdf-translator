"""Hand-written PDFs: legal but unusual page content. Everything here is made up for the test."""
import os, io, zlib
from PIL import Image
P = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "documents")
os.makedirs(P, exist_ok=True)

def build(objs, root=1):
    out = bytearray(b"%PDF-1.7\n%\xe2\xe3\xcf\xd3\n"); offs = {}
    for n in sorted(objs):
        offs[n] = len(out); out += b"%d 0 obj\n" % n + objs[n] + b"\nendobj\n"
    xref = len(out); size = max(objs) + 1
    out += b"xref\n0 %d\n0000000000 65535 f \n" % size
    for n in range(1, size): out += (b"%010d 00000 n \n" % offs[n]) if n in offs else b"0000000000 65535 f \n"
    out += b"trailer\n<< /Size %d /Root %d 0 R >>\nstartxref\n%d\n%%%%EOF\n" % (size, root, xref)
    return bytes(out)
def stream(d, data): return b"<< " + d + b" /Length %d >>\nstream\n" % len(data) + data + b"\nendstream"
def save(name, objs): open(os.path.join(P, name), "wb").write(build(objs)); print(name)
HELV = b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"
def font(base): return b"<< /Type /Font /Subtype /Type1 /BaseFont /" + base + (b"" if base in (b"Symbol", b"ZapfDingbats") else b" /Encoding /WinAnsiEncoding") + b" >>"
def simple(content, extra_page=b"", resources=b"/Font << /F1 4 0 R >>", more=None, media=b"[0 0 595 842]"):
    objs = {1: b"<< /Type /Catalog /Pages 2 0 R >>", 2: b"<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            3: b"<< /Type /Page /Parent 2 0 R /MediaBox " + media + b" /Resources << " + resources + b" >> /Contents 5 0 R " + extra_page + b" >>",
            4: HELV, 5: stream(b"", content)}
    objs.update(more or {}); return objs

# 1. every way of showing text, and things that only look like text operators
ops = b"""BT /F1 14 Tf 72 780 Td (Plain string shown with the simple operator) Tj ET
BT /F1 12 Tf 72 750 Td [(Ar) -20 (ray of pie) 10 (ces with small shifts between them)] TJ ET
BT /F1 12 Tf 14 TL 72 720 Td (First line of a pair) Tj (Second line shown by the quote operator) ' ET
BT /F1 12 Tf 14 TL 72 680 Td (Start of the next pair) Tj 2 1 (Third form with the double quote operator) " ET
BT /F1 12 Tf 72 640 Td <48657820737472696E67207772697474656E206173206E756D62657273> Tj ET
BT /F1 12 Tf 72 610 Td (Escapes: \\(round brackets\\), a back\\\\slash and octal \\101\\102\\103) Tj ET
BT /F1 12 Tf 72 580 Td (Nested (balanced (brackets)) inside one string) Tj ET
% a comment with (Tj) inside ) BT ET that must be skipped
BT /F1 12 Tf 72 550 Td (Text after a comment line) Tj ET
/Span << /ActualText (Tj \\) BT) /Lang (en-US) >> BDC BT /F1 12 Tf 72 520 Td (Marked content with a property list) Tj ET EMC
q 60 0 0 20 72 470 cm BI /W 6 /H 2 /BPC 8 /CS /G ID (Tj) ET BT (
EI Q
BT /F1 12 Tf 72 440 Td (Text after a small inline picture) Tj ET
BT /F1 12 Tf 1 0 0 1 72 410 Tm (Placed with a matrix, ) Tj (two strings in one text object) Tj ET
BT /F1 12 Tf 72 380 Td 2 Tc 5 Tw (Letter and word spacing set wide) Tj 0 Tc 0 Tw ET
BT /F1 12 Tf 72 350 Td 60 Tz (Condensed to sixty percent of the normal width) Tj 100 Tz ET
BT /F1 12 Tf 72 320 Td (Normal, ) Tj 5 Ts /F1 8 Tf (raised note) Tj 0 Ts /F1 12 Tf ( and normal again) Tj ET
BT /F1 12 Tf 0.9 0.1 0.1 rg 72 290 Td (Red words, ) Tj 0 0.4 0.8 rg (blue words, ) Tj 0 g (black words) Tj ET
BT /F1 12 Tf 72 260 Td 1 Tr 0.5 w (Outline only, drawn with a stroke) Tj 0 Tr ET
BT /F1 12 Tf 72 230 Td 3 Tr (Invisible words in render mode three) Tj 0 Tr ET
"""
save("raw-operators.pdf", simple(ops))

# 2. an inline picture whose bytes contain the end marker and operators
tricky = b"BT /F1 12 Tf 72 760 Td (Text before a tricky inline picture) Tj ET\nq 80 0 0 20 72 700 cm BI /W 8 /H 2 /BPC 8 /CS /G ID AB EI Q BT (x) T\nEI Q\nBT /F1 12 Tf 72 660 Td (Text after a tricky inline picture) Tj ET\n"
save("raw-inline-ei.pdf", simple(tricky))

# 3. text inside reusable drawings (form XObjects), nested, used twice and on two pages
fm2 = stream(b"/Type /XObject /Subtype /Form /BBox [0 0 400 60] /Resources << /Font << /F1 4 0 R >> >>", b"BT /F1 10 Tf 10 20 Td (Nested drawing: revision three of the guide) Tj ET")
fm1 = stream(b"/Type /XObject /Subtype /Form /BBox [0 0 400 100] /Resources << /Font << /F1 4 0 R >> /XObject << /Fm2 7 0 R >> >>", b"0.92 g 0 0 400 100 re f 0 g BT /F1 14 Tf 10 70 Td (Header in a reusable drawing: Maintenance guide) Tj ET /Fm2 Do")
objs = {1: b"<< /Type /Catalog /Pages 2 0 R >>", 2: b"<< /Type /Pages /Kids [3 0 R 8 0 R] /Count 2 >>",
        3: b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> /XObject << /Fm1 6 0 R >> >> /Contents 5 0 R >>",
        4: HELV, 5: stream(b"", b"q 1 0 0 1 72 700 cm /Fm1 Do Q\nq 0.7 0 0 0.7 72 560 cm /Fm1 Do Q\nBT /F1 12 Tf 72 500 Td (Text on the page itself, below two copies of the header) Tj ET"),
        6: fm1, 7: fm2,
        8: b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> /XObject << /Fm1 6 0 R >> >> /Contents 9 0 R >>",
        9: stream(b"", b"q 1 0 0 1 72 700 cm /Fm1 Do Q\nBT /F1 12 Tf 72 640 Td (Second page with the same header) Tj ET")}
save("raw-forms.pdf", objs)

# 4. a scan with a hidden text layer, as scanner software writes it
im = Image.open(os.path.join(P, "scan-straight.png")).convert("RGB"); buf = io.BytesIO(); im.save(buf, "JPEG", quality=80)
k = 595 / im.width
lines = ["The pump was switched off at seven in the morning.", "The seal of the main shaft was worn and has been replaced.", "The oil level was too low; two litres were added.",
         "The filter was clean and stays in use until the next check.", "All bolts were tightened with a torque of 25 Nm.", "The unit was started again at half past nine."]
c = b"q 595 0 0 842 0 0 cm /Im1 Do Q\nBT 3 Tr /F1 %.1f Tf %.1f %.1f Td (Service report of the pump station) Tj ET\n" % (im.width // 22 * k, im.width // 12 * k, 842 - (im.height // 14 * k + 0.8 * im.width // 22 * k))
for i, t in enumerate(lines * 3):
    c += b"BT 3 Tr /F1 %.1f Tf %.1f %.1f Td (%s) Tj ET\n" % (im.width // 42 * k, im.width // 12 * k, 842 - ((im.height // 6 + i * (im.width // 26)) * k + 0.8 * (im.width // 42) * k), t.encode())
c += b"BT 3 Tr /F1 %.1f Tf %.1f %.1f Td (Signature of the technician) Tj ET\n" % (im.width // 42 * k, im.width // 10 * k, 842 - (im.height * 4 // 5 * k + 0.8 * (im.width // 42) * k))
save("raw-ocr-layer.pdf", simple(c, resources=b"/Font << /F1 4 0 R >> /XObject << /Im1 6 0 R >>",
     more={6: stream(b"/Type /XObject /Subtype /Image /Width %d /Height %d /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode" % im.size, buf.getvalue())}))

# 5. a word used as a stencil: the colour shows only through the letters
clip = b"BT /F1 14 Tf 72 760 Td (Heading above a word that is cut out of a colour) Tj ET\nq BT /F1 72 Tf 72 620 Td 7 Tr (CLIPPED) Tj ET 0.8 0.1 0.1 rg 60 600 480 90 re f Q\nBT /F1 12 Tf 72 560 Td (Text below the cut-out word) Tj ET\n"
save("raw-clip-text.pdf", simple(clip))

# 6. letters without names: a font drawn in the file, no table that says which letter is which
t3 = (b"<< /Type /Font /Subtype /Type3 /FontBBox [0 0 600 700] /FontMatrix [0.001 0 0 0.001 0 0] /FirstChar 65 /LastChar 67 /Widths [600 600 600] "
      b"/Encoding << /Type /Encoding /Differences [65 /g1 /g2 /g3] >> /CharProcs << /g1 7 0 R /g2 8 0 R /g3 9 0 R >> /Resources << >> >>")
save("raw-no-unicode.pdf", simple(b"BT /F1 12 Tf 72 760 Td (A heading in a normal font) Tj ET\nBT /F2 20 Tf 72 700 Td (ABCA BAC CAB) Tj ET\nBT /F1 12 Tf 72 660 Td (Text below the unnamed letters) Tj ET\n",
     resources=b"/Font << /F1 4 0 R /F2 6 0 R >>", more={6: t3, 7: stream(b"", b"600 0 d0 50 0 500 700 re f"), 8: stream(b"", b"600 0 d0 50 0 500 350 re f"), 9: stream(b"", b"600 0 d0 50 0 250 700 re f 300 0 250 300 re f")}))

# 7. a real form: field with a value, a push button with a caption, a note
ap_text = stream(b"/Type /XObject /Subtype /Form /BBox [0 0 200 20] /Resources << /Font << /Helv 4 0 R >> >>", b"/Tx BMC q BT /Helv 12 Tf 2 5 Td (Anna Berg) Tj ET Q EMC")
ap_btn = stream(b"/Type /XObject /Subtype /Form /BBox [0 0 140 24] /Resources << /Font << /Helv 4 0 R >> >>", b"0.85 g 0 0 140 24 re f 0 g BT /Helv 12 Tf 14 7 Td (Send the report) Tj ET")
ap_note = stream(b"/Type /XObject /Subtype /Form /BBox [0 0 220 40] /Resources << /Font << /Helv 4 0 R >> >>", b"1 1 0.6 rg 0 0 220 40 re f 0 g BT /Helv 10 Tf 6 22 Td (Checked by the shift leader) Tj 0 -12 Td (on the night shift) Tj ET")
objs = simple(b"BT /F1 16 Tf 72 760 Td (Fault report) Tj ET\nBT /F1 12 Tf 72 696 Td (Name of the operator:) Tj ET\nBT /F1 12 Tf 72 600 Td (Describe the fault in your own words.) Tj ET\n",
              extra_page=b"/Annots [6 0 R 7 0 R 8 0 R]")
objs[1] = b"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 7 0 R] /DA (/Helv 12 Tf 0 g) /DR << /Font << /Helv 4 0 R >> >> >> >>"
objs.update({6: b"<< /Type /Annot /Subtype /Widget /FT /Tx /T (operator) /TU (Name of the operator) /V (Anna Berg) /DA (/Helv 12 Tf 0 g) /Rect [210 690 410 710] /F 4 /P 3 0 R /AP << /N 9 0 R >> >>",
             7: b"<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /T (send) /MK << /CA (Send the report) >> /Rect [72 640 212 664] /F 4 /P 3 0 R /AP << /N 10 0 R >> >>",
             8: b"<< /Type /Annot /Subtype /FreeText /Contents (Checked by the shift leader on the night shift) /DA (/Helv 10 Tf 0 g) /Rect [300 740 520 780] /F 4 /P 3 0 R /AP << /N 11 0 R >> >>",
             9: ap_text, 10: ap_btn, 11: ap_note})
save("raw-acroform.pdf", objs)

# 8. two languages in layers, one switched off
objs = simple(b"/OC /L1 BDC BT /F1 14 Tf 72 760 Td (Visible layer: switch the pump off first) Tj ET EMC\n/OC /L2 BDC BT /F1 14 Tf 72 760 Td (Hidden layer: zuerst die Pumpe ausschalten) Tj ET EMC\nBT /F1 12 Tf 72 720 Td (Text outside the layers) Tj ET\n",
              resources=b"/Font << /F1 4 0 R >> /Properties << /L1 6 0 R /L2 7 0 R >>")
objs[1] = b"<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [6 0 R 7 0 R] /D << /ON [6 0 R] /OFF [7 0 R] /Order [6 0 R 7 0 R] >> >> >>"
objs.update({6: b"<< /Type /OCG /Name (English) >>", 7: b"<< /Type /OCG /Name (Deutsch) >>"})
save("raw-layers.pdf", objs)

# 9. page boxes that do not start at zero, a page scale, turned and cut pages
def page(n, c, box, extra=b""): return {n: b"<< /Type /Page /Parent 2 0 R /MediaBox " + box + b" /Resources << /Font << /F1 4 0 R >> >> /Contents %d 0 R " % (n + 1) + extra + b" >>", n + 1: stream(b"", c)}
objs = {1: b"<< /Type /Catalog /Pages 2 0 R >>", 2: b"<< /Type /Pages /Kids [10 0 R 12 0 R 14 0 R 16 0 R] /Count 4 >>", 4: HELV}
body = b"BT /F1 16 Tf %d %d Td (%s) Tj ET\nBT /F1 11 Tf %d %d Td (The pump must be switched off before the cover is opened.) Tj 0 -16 Td (Check the oil level every morning and write it down.) Tj ET\n0.5 w %d %d 300 60 re S\n"
objs.update(page(10, body % (-40, 640, b"Page box that starts at minus one hundred", -40, 600, -40, 500), b"[-100 -100 495 742]"))
objs.update(page(12, body % (20, 380, b"Page with a scale of two", 20, 350, 20, 250), b"[0 0 400 421]", b"/UserUnit 2"))
objs.update(page(14, body % (72, 640, b"Turned by ninety degrees and cut", 72, 600, 72, 500), b"[0 0 595 842]", b"/Rotate 90 /CropBox [40 440 560 700]"))
objs.update(page(16, body % (-40, 640, b"Turned by 270 degrees, box from minus one hundred", -40, 600, -40, 500), b"[-100 -100 495 742]", b"/Rotate 270"))
save("raw-boxes.pdf", objs)

# 10. one text object spread over three content streams
objs = simple(b"")
objs[3] = b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents [5 0 R 6 0 R 7 0 R] >>"
objs.update({5: stream(b"", b"q BT /F1 12 Tf 72 760 Td (First part of a text object,) Tj"), 6: stream(b"", b"0 -16 Td (its middle in a second stream) Tj"), 7: stream(b"", b"0 -16 Td (and its end in a third one) Tj ET Q\nBT /F1 12 Tf 72 680 Td (A separate line after it) Tj ET")})
save("raw-split-streams.pdf", objs)

# 11. the 14 standard fonts, not embedded
c = b""
for i, (f, t) in enumerate([(b"F1", b"Helvetica: the pump must be switched off"), (b"F2", b"Helvetica bold: the pump must be switched off"), (b"F3", b"Helvetica oblique: the pump must be switched off"),
                            (b"F4", b"Times roman: the pump must be switched off"), (b"F5", b"Times bold italic: the pump must be switched off"), (b"F6", b"Courier: the pump must be switched off"),
                            (b"F7", b"abgd pS W"), (b"F8", b"4 8 n l")]):
    c += b"BT /%s 14 Tf 72 %d Td (%s) Tj ET\n" % (f, 760 - 34 * i, t)
names = [b"Helvetica", b"Helvetica-Bold", b"Helvetica-Oblique", b"Times-Roman", b"Times-BoldItalic", b"Courier", b"Symbol", b"ZapfDingbats"]
objs = simple(c, resources=b"/Font << " + b" ".join(b"/F%d %d 0 R" % (i + 1, 20 + i) for i in range(8)) + b" >>", more={20 + i: font(n) for i, n in enumerate(names)})
save("raw-standard-fonts.pdf", objs)
