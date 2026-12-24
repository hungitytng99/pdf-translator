using System.Text;

namespace PdfTranslator.Tests;

/// Writes a PDF command by command, for what a drawing library does not produce: rare text operators, rotated pages, links, bookmarks.
sealed class RawPdf
{
    readonly List<string> _objects = ["", ""]; // 1: catalog, 2: list of pages
    readonly List<int> _pages = [];
    readonly StringBuilder _fonts = new(), _forms = new();

    public string Catalog { get; set; } = "";
    public string Info { get; set; } = "";

    public RawPdf()
    {
        Font("F1", "Helvetica");
        Font("F2", "Courier");
    }

    public int Add(string body) { _objects.Add(body); return _objects.Count; }

    public void Change(int number, Func<string, string> change) => _objects[number - 1] = change(_objects[number - 1]);

    int Stream(string entries, string data) => Add($"<< {entries} /Length {data.Length} >>\nstream\n{data}\nendstream");

    void Font(string name, string font) => _fonts.Append($"/{name} {Add($"<< /Type /Font /Subtype /Type1 /BaseFont /{font} /Encoding /WinAnsiEncoding >>")} 0 R ");

    /// A font where every letter is half as wide as high, and where some codes stand for other letters.
    public void Font(string name, string font, IReadOnlyDictionary<char, char> letters)
    {
        string map = string.Concat(Enumerable.Range(32, 95).Select(c => $"<{c:X2}> <{(int)letters.GetValueOrDefault((char)c, (char)c):X4}>\n"));
        int unicode = Stream("", $"/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /X def /CMapType 2 def 1 begincodespacerange <00> <FF> endcodespacerange\n95 beginbfchar\n{map}endbfchar endcmap end end");
        int about = Add($"<< /Type /FontDescriptor /FontName /{font} /Flags 32 /FontBBox [0 -200 500 800] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 >>");
        _fonts.Append($"/{name} {Add($"<< /Type /Font /Subtype /Type1 /BaseFont /{font} /FirstChar 32 /LastChar 126 /Widths [{string.Concat(Enumerable.Repeat("500 ", 95))}] /Encoding /WinAnsiEncoding /FontDescriptor {about} 0 R /ToUnicode {unicode} 0 R >>")} 0 R ");
    }

    /// A drawing that pages can share.
    public void Form(string name, string content) =>
        _forms.Append($"/{name} {Stream($"/Type /XObject /Subtype /Form /BBox [0 0 595 842] /Resources << /Font << {_fonts} >> >>", content)} 0 R ");

    /// <param name="entries">more entries for the page, like /Rotate 90</param>
    public void Page(string content, string entries = "")
    {
        int stream = Stream("", content);
        _pages.Add(Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] {entries} /Resources << /Font << {_fonts} >> /XObject << {_forms} >> >> /Contents {stream} 0 R >>"));
    }

    /// The number of a page's object, for links and bookmarks.
    public int PageObject(int number) => _pages[number - 1];

    /// One line of text at a place counted from the top left.
    public static string Text(string text, double x, double y, double size = 12, string font = "F1") =>
        FormattableString.Invariant($"BT /{font} {size} Tf {x} {842 - y} Td ({text}) Tj ET\n");

    public static string Rule(double x1, double y1, double x2, double y2) => FormattableString.Invariant($"0.8 w {x1} {842 - y1} m {x2} {842 - y2} l S\n");

    public string Save(string folder)
    {
        _objects[0] = $"<< /Type /Catalog /Pages 2 0 R {Catalog} >>";
        _objects[1] = $"<< /Type /Pages /Count {_pages.Count} /Kids [{string.Concat(_pages.Select(p => $"{p} 0 R "))}] >>";
        int info = Add($"<< {Info} >>");
        var file = new StringBuilder("%PDF-1.7\n");
        var places = new List<int>();
        for (int i = 0; i < _objects.Count; i++) { places.Add(file.Length); file.Append($"{i + 1} 0 obj\n{_objects[i]}\nendobj\n"); }
        int table = file.Length;
        file.Append($"xref\n0 {places.Count + 1}\n0000000000 65535 f \n");
        foreach (int place in places) file.Append($"{place:0000000000} 00000 n \n");
        file.Append($"trailer\n<< /Size {places.Count + 1} /Root 1 0 R /Info {info} 0 R >>\nstartxref\n{table}\n%%EOF\n");
        string path = Path.Combine(folder, "raw.pdf");
        File.WriteAllText(path, file.ToString(), Encoding.Latin1);
        return path;
    }
}
