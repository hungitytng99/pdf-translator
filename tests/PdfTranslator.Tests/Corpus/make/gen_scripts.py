# One sentence per writing system (all written for this test). input.pdf holds English placeholders,
# reference.pdf is the same page with the sentences set by the browser: what a correct result looks like.
import unicodedata, subprocess, os
S = [("Arabic", "يجب إيقاف المضخة قبل فتح الغطاء (القيمة 12–15 لتر)."),
     ("Hebrew", "יש לכבות את המשאבה לפני פתיחת המכסה."),
     ("Urdu", "ڈھکن کھولنے سے پہلے پمپ کو بند کرنا ضروری ہے۔"),
     ("Arabic with Latin", "يجب إيقاف Model X-200 قبل الفتح (12 mm)."),
     ("Hindi", "ढक्कन खोलने से पहले पंप को बंद करना आवश्यक है।"),
     ("Bengali", "ঢাকনা খোলার আগে পাম্পটি অবশ্যই বন্ধ করতে হবে।"),
     ("Tamil", "மூடியைத் திறப்பதற்கு முன் பம்பை அணைக்க வேண்டும்."),
     ("Telugu", "కవర్ తెరవడానికి ముందు పంపును ఆపివేయాలి."),
     ("Malayalam", "അടപ്പ് തുറക്കുന്നതിന് മുമ്പ് പമ്പ് ഓഫ് ചെയ്യണം."),
     ("Sinhala", "පියන විවෘත කිරීමට පෙර පොම්පය නිවා දැමිය යුතුය."),
     ("Thai", "ต้องปิดปั๊มก่อนเปิดฝาครอบทุกครั้ง"),
     ("Lao", "ຕ້ອງປິດປໍ້າກ່ອນເປີດຝາທຸກຄັ້ງ"),
     ("Khmer", "ត្រូវបិទស្នប់មុនពេលបើកគម្រប។"),
     ("Burmese", "အဖုံးမဖွင့်မီ ပန့်ကို ပိတ်ရမည်။"),
     ("Tibetan", "ཁ་ལེབ་མ་ཕྱེ་གོང་འཕྲུལ་འཁོར་གསོད་དགོས།"),
     ("Chinese", "打开盖子之前，必须先关闭泵的电源。"),
     ("Japanese", "カバーを開ける前に、必ずポンプの電源を切ってください。"),
     ("Korean", "덮개를 열기 전에 반드시 펌프를 꺼야 합니다."),
     ("Vietnamese", "Phải tắt máy bơm trước khi mở nắp."),
     ("Vietnamese, marks as separate characters", unicodedata.normalize("NFD", "Phải tắt máy bơm trước khi mở nắp.")),
     ("Russian", "Перед открытием крышки насос необходимо выключить."),
     ("Greek", "Η αντλία πρέπει να σβήνει πριν ανοίξει το κάλυμμα."),
     ("Armenian", "Կափարիչը բացելուց առաջ պոմպը պետք է անջատել։"),
     ("Georgian", "სახურავის გახსნამდე ტუმბო უნდა გამოირთოს."),
     ("Amharic", "ክዳኑን ከመክፈትዎ በፊት ፓምፑ መጥፋት አለበት።"),
     ("Emoji sequences", "Warning ⚠️ family 👨‍👩‍👧 flag 🇻🇳 thumbs 👍🏽 done ✅"),
     ("Javanese", "ꦥꦺꦴꦩ꧀ꦥ ꦏꦸꦢꦸ ꦢꦶꦥꦠꦺꦤꦶ ꦱꦢꦸꦫꦸꦁꦔꦺ ꦠꦸꦠꦸꦥ꧀ ꦢꦶꦧꦸꦏꦏ꧀"),
     ("Mongolian script", "ᠮᠣᠩᠭᠣᠯ ᠪᠢᠴᠢᠭ ᠨᠠᠰᠣᠰ ᠢ ᠤᠨᠲᠠᠷᠠᠭᠠᠨᠠ")]
css = "@page{size:A4;margin:14mm} body{font-family:Helvetica,Arial,sans-serif;font-size:10.5pt} p{margin:0} .lab{font-size:7pt;color:#666;margin-top:5.2pt} .txt{font-size:12pt;line-height:1.5}"
def html(name, rows):
    open(name, "w", encoding="utf-8").write(f'<!doctype html><html><head><meta charset="utf-8"><style>{css}</style></head><body>' + "".join(f'<p class=lab>{i + 1:02} {lab}</p><p class=txt dir=auto>{t}</p>' for i, (lab, t) in enumerate(rows)) + "</body></html>")
html("input.html", [(lab, f"Sentence {i + 1:02}: The pump must be switched off before the cover is opened today.") for i, (lab, _) in enumerate(S)])
html("reference.html", S)
open("samples.txt", "w", encoding="utf-8").write("\n".join(t for _, t in S) + "\n")
chrome = "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
for n in ("input", "reference"):
    subprocess.run([chrome, "--headless=new", "--disable-gpu", "--no-pdf-header-footer", f"--print-to-pdf={os.path.abspath(n)}.pdf", "file://" + os.path.abspath(n + ".html")], capture_output=True, timeout=120)
    print(n, os.path.getsize(n + ".pdf"))
