# Self-made test documents: every text here is written for this test, nothing is copied from a real document.
import os, random
random.seed(7)
H = "html"
def page(name, body, css=""):
    open(f"{H}/{name}.html", "w", encoding="utf-8").write(f"""<!doctype html><html><head><meta charset="utf-8"><style>
@page {{ size: A4; margin: 18mm; }} body {{ font-family: Helvetica, Arial, sans-serif; font-size: 10.5pt; line-height: 1.35; }}
h1 {{ font-size: 20pt; }} h2 {{ font-size: 13pt; margin-top: 14pt; }} table {{ border-collapse: collapse; }} td, th {{ border: 0.6pt solid #444; padding: 2pt 4pt; }}
{css}</style></head><body>{body}</body></html>""")

S = ["The pump must be switched off before the cover is opened.", "Check the oil level every morning and write the value into the log.",
     "A worn seal lets water into the housing and damages the bearing.", "Tighten the four bolts crosswise with a torque of 25 Nm.",
     "The operator reports every deviation to the shift leader at once.", "Spare parts are ordered with the form in the appendix.",
     "After 500 hours the filter is replaced, whatever its condition.", "Never bypass the safety switch, not even for a test run.",
     "The temperature of the coolant must stay between 60 and 85 °C.", "Clean the sensor with a dry cloth; solvents destroy the coating."]
def para(n): return " ".join(random.choice(S) for _ in range(n))

# 1. two-column article with justified text, superscripts, a link, footnotes
page("article", f"""<h1>Maintenance of the cooling unit</h1><p><i>Internal guide, revision 3</i></p>
<div class="cols"><h2>1 Purpose</h2><p>{para(6)}<sup>1</sup> {para(3)}</p><h2>2 Daily checks</h2><p>{para(7)} See <a href="https://example.org/manual">the full manual</a> for details. {para(4)}</p>
<h2>3 Weekly checks</h2><p>{para(9)}</p><blockquote>{para(2)}</blockquote><p>{para(8)}</p><h2>4 Faults</h2><p>{para(10)} <b>Stop the unit</b> when the pressure exceeds 6.5 bar. {para(6)}</p><p>{para(12)}</p><p>{para(12)}</p></div>
<hr><p style="font-size:8pt"><sup>1</sup> The interval is halved in dusty rooms.</p>""", ".cols { column-count: 2; column-gap: 8mm; text-align: justify; hyphens: auto; }")

# 2. dense ruled table, merged cells, and a table without any rules
rows = "".join(f"<tr><td>{i}</td><td>Valve {chr(65+i%6)}{i:02d}</td><td>{random.choice(['open','closed','worn','leaking','not checked'])}</td><td>{random.randint(1,99)}.{random.randint(0,9)}</td><td>{random.randint(100,999)}</td><td>{random.choice(['yes','no','none'])}</td><td>{random.choice(S)[:38]}</td><td>{random.choice(['A. Berg','M. Lind','J. Holt'])}</td></tr>" for i in range(1, 46))
plain = "".join(f"<tr><td>{random.choice(['Motor','Gear box','Fan','Heater'])} {i}</td><td>{random.randint(1,40)} kW</td><td>{random.randint(200,900)} rpm</td><td>{random.choice(['in use','spare','scrapped'])}</td></tr>" for i in range(1, 15))
page("table", f"""<h2>Inspection list, line 4</h2><table style="font-size:7.5pt;width:100%"><tr><th rowspan="2">No.</th><th rowspan="2">Part</th><th colspan="3">Result of the inspection</th><th rowspan="2">Fault</th><th rowspan="2">Remark</th><th rowspan="2">Inspector</th></tr>
<tr><th>State</th><th>Play (mm)</th><th>Hours</th></tr>{rows}</table>
<h2>Machines without a frame around the cells</h2><table class="plain" style="width:70%">{plain}</table>""", ".plain td { border: none; padding: 1pt 10pt 1pt 0; }")

# 3. right-to-left scripts
page("rtl", """<div dir="rtl" style="font-size:13pt"><h1>دليل صيانة المضخة</h1><p>يجب إيقاف المضخة قبل فتح الغطاء. افحص مستوى الزيت كل صباح (القيمة بين 12 و 15 لتر) واكتبه في السجل رقم A-204.</p>
<p>يتم استبدال الفلتر بعد 500 ساعة تشغيل. درجة حرارة سائل التبريد 60–85 °C.</p><table><tr><th>الجزء</th><th>الحالة</th><th>الملاحظة</th></tr><tr><td>صمام 1</td><td>مفتوح</td><td>لا يوجد</td></tr><tr><td>صمام 2</td><td>مغلق</td><td>تسرب بسيط</td></tr></table>
<h2>עברית</h2><p>יש לכבות את המשאבה לפני פתיחת המכסה. בדוק את מפלס השמן (בין 12 ל-15 ליטר) בכל בוקר.</p></div>""")

# 4. Japanese: horizontal, vertical, mixed with Latin
page("cjk", """<h1>冷却装置の保守手順</h1><p>カバーを開ける前に、必ずポンプの電源を切ってください。毎朝オイルの量を確認し、値を記録簿に記入します。フィルターは500時間ごとに交換します（状態にかかわらず）。</p>
<p>冷却水の温度は60～85℃の範囲に保ちます。異常があれば、すぐに班長へ報告してください。</p>
<div style="writing-mode: vertical-rl; height: 90mm; font-size: 12pt; border: 1px solid #888; padding: 4mm">安全スイッチを決して無効にしないでください。試運転のときも同じです。部品の注文には付録の用紙を使います。摩耗したシールは軸受を傷めます。</div>
<table style="margin-top:6mm"><tr><th>部品</th><th>状態</th><th>備考</th></tr><tr><td>バルブA01</td><td>開</td><td>なし</td></tr><tr><td>バルブB02</td><td>閉</td><td>漏れあり</td></tr></table>""", "body { font-family: 'Hiragino Sans', 'Hiragino Mincho ProN', sans-serif; }")

# 5. visual effects: turned text, gradients, transparency, spacing, hidden text
page("effects", """<h1>Signs and labels</h1>
<div style="position:relative;height:60mm"><div style="position:absolute;left:10mm;top:25mm;transform:rotate(-30deg);font-size:16pt">Turned by thirty degrees</div>
<div style="position:absolute;left:90mm;top:20mm;transform:rotate(90deg);font-size:12pt">Read from the side</div>
<div style="position:absolute;left:120mm;top:5mm;transform:rotate(180deg);font-size:12pt">Upside down note</div>
<div style="position:absolute;left:60mm;top:40mm;transform:skewX(-25deg) scaleX(1.4);font-size:14pt">Slanted and stretched</div></div>
<div style="background:linear-gradient(90deg,#103a7a,#9fd3ff);color:#fff;padding:5mm;font-size:15pt">White words on a colour that changes from left to right</div>
<div style="background:repeating-linear-gradient(45deg,#f3d27a 0 6px,#fff 6px 12px);padding:4mm;font-size:12pt">Warning text on a striped background</div>
<p style="opacity:0.35;font-size:14pt">This sentence is printed pale, at about a third of full strength.</p>
<p style="letter-spacing:0.5em;font-size:11pt">WIDELY SPACED HEADING</p>
<p style="font-size:26pt;color:#fff;-webkit-text-stroke:1px #b00;">Outlined letters only</p>
<p style="font-size:4.5pt">Very small print: the guarantee ends when the seal on the housing is broken or the unit was opened by someone else.</p>
<p style="font-size:60pt;margin:0;line-height:1">Huge</p>
<div style="position:relative;height:16mm"><span style="position:absolute;left:0;top:2mm">This text lies below a grey bar and cannot be seen.</span><div style="position:absolute;left:0;top:0;width:120mm;height:10mm;background:#777"></div></div>
<p style="color:#fff">White words on white paper that nobody can see.</p>
<p><span style="text-decoration:underline">Underlined words</span>, <span style="text-decoration:line-through">struck out words</span>, <span style="background:#ff0">marked words</span> and <span style="font-variant:small-caps">Small Capitals</span> in one line.</p>""")

# 6. lists, check boxes, leaders, code
page("lists", f"""<h1>Contents</h1>{''.join(f'<div class="toc"><span>{i} {t}</span><span class="dots"></span><span>{p}</span></div>' for i,(t,p) in enumerate([('Purpose of this guide',3),('Daily checks before the shift',5),('Weekly checks',9),('What to do when a fault occurs',14),('Ordering spare parts',21)],1))}
<h2>Steps</h2><ol><li>Switch off the pump.<ul><li>Wait until the shaft stands still.</li><li>Lock the main switch.<ul><li>Keep the key with you.</li></ul></li></ul></li><li>{para(3)}</li><li>Open the cover.</li></ol>
<h2>Check list</h2><p>&#9744; Oil level checked &nbsp;&nbsp;&nbsp; &#9745; Filter replaced &nbsp;&nbsp;&nbsp; &#9744; Seal without damage</p>
<p><span class="box"></span> Bolts tightened &nbsp; <span class="box"></span> Log signed</p>
<dl><dt><b>Torque</b></dt><dd>The force with which a bolt is tightened.</dd><dt><b>Play</b></dt><dd>The free movement between two parts.</dd></dl>
<pre>if (pressure &gt; 6.5) {{ stopUnit(); }}   // the limit in bar
log.write("unit stopped");</pre><p>Name: ______________________ &nbsp; Date: ____ / ____ / ________ &nbsp; (day / month / year)</p>""",
".toc { display:flex; } .dots { flex:1; border-bottom: 1pt dotted #000; margin: 0 2mm 3pt; } .box { display:inline-block; width:8pt; height:8pt; border:1pt solid #000; vertical-align:-1pt; }")

# 7. formulas and units
page("math", """<h1>Calculation of the flow</h1><p>The flow <i>Q</i> follows from the speed <i>v</i> and the area <i>A</i> of the pipe: <math><mi>Q</mi><mo>=</mo><mi>v</mi><mo>·</mo><mi>A</mi></math>. With a round pipe the area is
<math><mi>A</mi><mo>=</mo><mfrac><mrow><mi>π</mi><msup><mi>d</mi><mn>2</mn></msup></mrow><mn>4</mn></mfrac></math>, where <i>d</i> is the inner diameter.</p>
<p>The loss of pressure is <math><mi>Δ</mi><mi>p</mi><mo>=</mo><mi>λ</mi><mfrac><mi>l</mi><mi>d</mi></mfrac><mfrac><mrow><mi>ρ</mi><msup><mi>v</mi><mn>2</mn></msup></mrow><mn>2</mn></mfrac></math> and grows with the square of the speed.</p>
<p>Water has the formula H<sub>2</sub>O; the area is given in m<sup>2</sup> and the flow in m<sup>3</sup>/h. At 20 °C the density is 998 kg/m<sup>3</sup>.</p>
<p><math display="block"><msqrt><mrow><msup><mi>a</mi><mn>2</mn></msup><mo>+</mo><msup><mi>b</mi><mn>2</mn></msup></mrow></msqrt><mo>=</mo><mi>c</mi></math></p>""")

# 8. many pages
page("long", "".join(f"<h2>{i} Section about part {i}</h2><p>{para(14)}</p><p>{para(16)}</p><p>{para(12)}</p>" for i in range(1, 181)))

# 9. text in a drawing: along a curve, labels of a chart
page("svgtext", """<h1>Drawing with labels</h1><svg width="170mm" height="150mm" viewBox="0 0 680 600" style="font-family:Helvetica,Arial,sans-serif">
<rect x="10" y="10" width="660" height="580" fill="#f4f7fb" stroke="#345"/><path id="arc" d="M 80 260 A 260 200 0 0 1 600 260" fill="none" stroke="#99a"/>
<text font-size="22"><textPath href="#arc" startOffset="6%">Direction of flow through the upper pipe of the unit</textPath></text>
<circle cx="340" cy="380" r="110" fill="#cfe3ff" stroke="#345"/><text x="340" y="385" text-anchor="middle" font-size="20">Pump housing</text>
<line x1="450" y1="380" x2="600" y2="330" stroke="#345"/><text x="605" y="330" font-size="14">Outlet</text>
<line x1="230" y1="380" x2="90" y2="430" stroke="#345"/><text x="85" y="435" font-size="14" text-anchor="end">Inlet</text>
<text x="40" y="560" font-size="13" transform="rotate(-90 40 560)">Pressure in bar</text><text x="340" y="575" font-size="13" text-anchor="middle">Time in minutes</text>
<g font-size="11"><text x="120" y="520">0</text><text x="220" y="520">10</text><text x="320" y="520">20</text><text x="420" y="520">30</text><text x="520" y="520">40</text></g>
<text x="500" y="120" font-size="16" fill="#b00" transform="rotate(25 500 120)">Hot surface!</text></svg>""")

# 10. scripts that need shaping or have no spaces
page("multilang", """<h1>Language samples</h1><p style="font-size:13pt">ภาษาไทย: ต้องปิดปั๊มก่อนเปิดฝาครอบทุกครั้ง และตรวจสอบระดับน้ำมันทุกเช้า</p>
<p style="font-size:13pt">हिन्दी: ढक्कन खोलने से पहले पंप को बंद करना आवश्यक है। हर सुबह तेल का स्तर जाँचें।</p>
<p style="font-size:13pt">한국어: 덮개를 열기 전에 반드시 펌프를 꺼야 합니다. 매일 아침 오일 양을 확인하십시오.</p>
<p style="font-size:13pt">Tiếng Việt: Phải tắt máy bơm trước khi mở nắp. Kiểm tra mức dầu mỗi buổi sáng.</p>
<p style="font-size:13pt">Русский: Перед открытием крышки насос необходимо выключить. Проверяйте уровень масла каждое утро.</p>
<p style="font-size:13pt">Ελληνικά: Η αντλία πρέπει να σβήνει πριν ανοίξει το κάλυμμα.</p><p style="font-size:13pt">Signs: ✔ done, ✘ open, ⚠ danger, → next step, 😀 smile</p>""")

# 11. a form with fields (LibreOffice turns them into form fields of the PDF)
page("form", """<h1>Fault report</h1><form><p>Name of the operator: <input type="text" value="Anna Berg" size="30"></p><p>Machine: <input type="text" value="Press 7" size="20"> Shift: <select><option>Early shift</option><option>Late shift</option></select></p>
<p><input type="checkbox" checked> The unit was stopped &nbsp; <input type="checkbox"> The shift leader was informed</p><p>Description of the fault:<br><textarea rows="4" cols="60">Oil leaks from the seal of the main shaft.</textarea></p><p><input type="submit" value="Send the report"></p></form>""")
print("html written:", sorted(os.listdir(H)))
