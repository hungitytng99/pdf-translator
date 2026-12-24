import io, os, random
import matplotlib; matplotlib.use("pdf")
import matplotlib.pyplot as plt
import numpy as np
from PIL import Image, ImageDraw, ImageFont
from pypdf import PdfReader, PdfWriter, Transformation, PageObject
from pypdf.annotations import FreeText
from pypdf.generic import NameObject, NumberObject, ArrayObject, FloatObject
P = "../documents"
# charts: Type 3 fonts (matplotlib's default) and TrueType
for kind in (3, 42):
    plt.rcParams["pdf.fonttype"] = kind
    fig, ax = plt.subplots(1, 2, figsize=(8.3, 4.5))
    x = np.arange(0, 40, 2)
    ax[0].plot(x, 3 + np.sin(x / 6), label="Pressure of pump A"); ax[0].plot(x, 2.5 + np.cos(x / 5), label="Pressure of pump B")
    ax[0].set_xlabel("Time in minutes"); ax[0].set_ylabel("Pressure in bar"); ax[0].set_title("Pressure during the test run"); ax[0].legend()
    ax[0].annotate("Valve opens", xy=(18, 3.1), xytext=(22, 3.8), arrowprops=dict(arrowstyle="->"))
    ax[1].bar(["Seal", "Bearing", "Filter", "Sensor"], [12, 7, 19, 4]); ax[1].set_title("Faults by part"); ax[1].tick_params(axis="x", rotation=45)
    ax[1].set_ylabel(r"Number of faults, $n = \sum_i n_i$")
    fig.suptitle("Report of week 12"); fig.tight_layout(); fig.savefig(f"{P}/plot-fonttype{kind}.pdf"); plt.close(fig)

def save(w, name, **kw):
    with open(f"{P}/{name}.pdf", "wb") as f: w.write(f)

src = f"{P}/chrome-article.pdf"
# turned pages and a crop box
w = PdfWriter(clone_from=src)
for i, pg in enumerate(w.pages): pg.rotate(90 if i % 2 == 0 else 270)
save(w, "var-rotated")
w = PdfWriter(clone_from=f"{P}/chrome-table.pdf")
pg = w.pages[0]; pg.cropbox = ArrayObject([FloatObject(60), FloatObject(200), FloatObject(520), FloatObject(780)])
save(w, "var-cropped")
# two pages on one sheet, as printed hand-outs are: each page becomes a drawing that is scaled and turned
r = PdfReader(src); w = PdfWriter()
sheet = w.add_blank_page(width=842, height=595)
for i in range(min(2, len(r.pages))):
    sheet.merge_transformed_page(r.pages[i], Transformation().scale(0.68).translate(20 + i * 415, 10))
save(w, "var-two-up")
# protected against changes (owner password only), and with a password to open
w = PdfWriter(clone_from=src); w.encrypt(user_password="", owner_password="owner-secret", algorithm="AES-256"); save(w, "var-owner-protected")
w = PdfWriter(clone_from=src); w.encrypt(user_password="open-me", owner_password="owner-secret", algorithm="AES-256"); save(w, "var-needs-password")
# comments on the page
w = PdfWriter(clone_from=src)
w.add_annotation(0, FreeText(text="Reviewer: please check this value again", rect=(60, 700, 320, 740), font_size="12pt", font_color="aa0000", border_color="aa0000", background_color="ffffcc"))
save(w, "var-comment")
# damaged files
data = open(src, "rb").read()
open(f"{P}/var-cut-off.pdf", "wb").write(data[: len(data) - 1500])
open(f"{P}/var-junk-before.pdf", "wb").write(b"X-Mailer: scanner 2.1\r\n\r\n" + data)
# an empty page between others, and a file with no text at all
w = PdfWriter(clone_from=src); w.insert_blank_page(width=595, height=842, index=1); save(w, "var-empty-page")
w = PdfWriter(); w.add_blank_page(width=595, height=842); save(w, "var-only-empty")
# unusual sizes
w = PdfWriter(); r = PdfReader(src)
big = w.add_blank_page(width=2384, height=3370); big.merge_transformed_page(r.pages[0], Transformation().scale(4))  # A0 poster
save(w, "var-poster-a0")
w = PdfWriter(); small = w.add_blank_page(width=150, height=100); small.merge_transformed_page(PdfReader(f"{P}/chrome-lists.pdf").pages[0], Transformation().scale(0.25).translate(0, -100))
save(w, "var-tiny-label")

# scans: a page as one picture
def scan(name, turn=0.0, mode="RGB", size=(1654, 2339), exif=None, fmt="PNG"):
    im = Image.new("RGB", size, (250, 248, 242)); d = ImageDraw.Draw(im)
    try: font = ImageFont.truetype("/System/Library/Fonts/Helvetica.ttc", size[0] // 42); bold = ImageFont.truetype("/System/Library/Fonts/Helvetica.ttc", size[0] // 22)
    except Exception: font = bold = ImageFont.load_default()
    d.text((size[0] // 12, size[1] // 14), "Service report of the pump station", font=bold, fill=(20, 20, 30))
    lines = ["The pump was switched off at seven in the morning.", "The seal of the main shaft was worn and has been replaced.", "The oil level was too low; two litres were added.",
             "The filter was clean and stays in use until the next check.", "All bolts were tightened with a torque of 25 Nm.", "The unit was started again at half past nine."]
    for i, t in enumerate(lines * 3): d.text((size[0] // 12, size[1] // 6 + i * size[0] // 26), t, font=font, fill=(25, 25, 35))
    d.rectangle((size[0] // 12, size[1] * 3 // 4, size[0] * 11 // 12, size[1] * 9 // 10), outline=(60, 60, 60), width=3)
    d.text((size[0] // 10, size[1] * 4 // 5), "Signature of the technician", font=font, fill=(25, 25, 35))
    if turn: im = im.rotate(turn, expand=True, fillcolor=(250, 248, 242), resample=Image.BICUBIC)
    if mode != "RGB": im = im.convert(mode)
    kw = {}
    if exif:
        e = Image.Exif(); e[0x0112] = exif; kw["exif"] = e
    im.save(f"{P}/{name}", fmt, **kw)
scan("scan-straight.png"); scan("scan-skewed-3deg.png", turn=3)
scan("scan-phone-sideways.jpg", turn=90, exif=6, fmt="JPEG")   # a phone photo: stored sideways, the tag says how to turn it
scan("scan-cmyk.jpg", mode="CMYK", fmt="JPEG"); scan("scan-grey-1bit.png", mode="1")
pass  # TIFF and BMP are not read yet: the tests write two small files of these types themselves
scan("scan-1200dpi.png", size=(7016, 9921))
im = Image.open(f"{P}/scan-straight.png"); im.save(f"{P}/scan-as-pdf.pdf", "PDF", resolution=200)   # what a scanner writes
print("\n".join(f"{os.path.getsize(os.path.join(P, f)):>10} {f}" for f in sorted(os.listdir(P))))
