using System.Globalization;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace PdfTranslator;

/// <summary>
/// Removes chosen text-showing operators from a page and copies every other byte unchanged,
/// so vector art, images, clipping and shading cannot be damaged.
/// Operators are numbered in drawing order, the same numbering PdfPig exposes as Letter.TextSequence.
/// </summary>
sealed class ContentStripper(PdfDocument doc, Func<int, bool> remove, IReadOnlyDictionary<int, double> advance)
{
    int _sequence, _kept;
    bool _onlyText;
    int _formCount;

    /// <summary>
    /// The page's formulas as a separate drawing, in the coordinates of the page: set with an offset they appear elsewhere, still sharp.
    /// Holds the lines of the page, such as fraction bars, but no pictures. Use a new ContentStripper that removes everything else.
    /// </summary>
    public PdfDictionary Extract(PdfPage page)
    {
        _onlyText = true;
        var from = page.Elements.GetDictionary("/Resources") ?? page.Resources;
        var resources = Copy(from);
        if (from.Elements.GetDictionary("/XObject") is { } objects) resources.Elements["/XObject"] = Copy(objects);
        var form = new PdfDictionary(doc);
        form.Elements.SetName("/Type", "/XObject");
        form.Elements.SetName("/Subtype", "/Form");
        form.Elements["/BBox"] = page.MediaBox.Clone();
        form.Elements["/Resources"] = resources;
        form.CreateStream(new PdfSharp.Pdf.Filters.FlateDecode().Encode(Process(Content(page), resources, 0)));
        form.Elements.SetName("/Filter", "/FlateDecode");
        doc.Internals.AddObject(form);
        return form;
    }

    PdfDictionary Copy(PdfDictionary from)
    {
        var copy = new PdfDictionary(doc);
        foreach (var key in from.Elements.Keys)
            copy.Elements[key] = from.Elements[key] is { } v && v is not PdfReference ? v.Clone() : from.Elements[key];
        return copy;
    }

    internal static byte[] Content(PdfPage page)
    {
        using var all = new MemoryStream();
        foreach (var item in page.Contents)
        {
            if (item.Stream is not { } s) continue;
            all.Write(s.UnfilteredValue);
            all.WriteByte((byte)'\n');
        }
        return all.ToArray();
    }

    public void Strip(PdfPage page)
    {
        byte[] result = Process(Content(page), page.Elements.GetDictionary("/Resources") ?? page.Resources, 0);
        page.Contents.Elements.Clear();
        page.Contents.AppendContent().CreateStream(result);
    }

    byte[] Process(byte[] src, PdfDictionary? resources, int depth)
    {
        using var dst = new MemoryStream(src.Length);
        var operands = new List<(int Start, int End)>();
        int pos = 0, start = 0;

        while (NextToken(src, ref pos, out int ts, out bool isOperator))
        {
            if (!isOperator) { operands.Add((ts, pos)); continue; }
            string op = Encoding.Latin1.GetString(src, ts, pos - ts);
            string? replacement = null;

            if (op is "Tj" or "TJ" or "'" or "\"")
            {
                int seq = ++_sequence;
                if (remove(seq))
                {
                    // Keep the text cursor where it would have been: later kept text may depend on it.
                    string move = (advance.TryGetValue(seq, out double a) | (a -= op == "TJ" ? Margins(src, operands) : 0) != 0)
                        ? $"[{(-a).ToString("0.###", CultureInfo.InvariantCulture)}] TJ" : "";
                    string Arg(int i) => Encoding.Latin1.GetString(src, operands[i].Start, operands[i].End - operands[i].Start);
                    replacement = op switch
                    {
                        "'" => "T* " + move,
                        "\"" when operands.Count >= 3 => $"{Arg(0)} Tw {Arg(1)} Tc T* {move}",
                        _ => move,
                    };
                }
                else _kept++;
            }
            else if (op == "Do" && operands.Count > 0 && depth < 12)
            {
                string name = Encoding.Latin1.GetString(src, operands[^1].Start, operands[^1].End - operands[^1].Start);
                int before = _kept;
                replacement = ProcessForm(name, resources, depth);
                if (_onlyText && _kept == before) replacement = "";
            }
            else if (op == "BI") { SkipInlineImage(src, ref pos); if (_onlyText) replacement = ""; }
            else if (op == "sh" && _onlyText) replacement = "";

            if (replacement is null) dst.Write(src, start, pos - start);
            else dst.Write(Encoding.Latin1.GetBytes("\n" + replacement + "\n"));
            start = pos;
            operands.Clear();
        }
        dst.Write(src, start, src.Length - start);
        return dst.ToArray();
    }

    /// The numbers before the first and after the last string of a TJ array move the cursor too.
    static double Margins(byte[] src, List<(int Start, int End)> operands)
    {
        if (operands.Count == 0 || src[operands[^1].Start] != '[') return 0;
        double sum = 0, pending = 0;
        bool first = true;
        for (int p = operands[^1].Start + 1; p < operands[^1].End - 1 && NextToken(src, ref p, out int start, out _);)
        {
            if (src[start] is (byte)'(' or (byte)'<') { if (first) sum += pending; first = false; pending = 0; }
            else if (double.TryParse(Encoding.Latin1.GetString(src, start, p - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) pending += n;
        }
        return sum + pending;
    }

    /// Forms can be shared between pages, so a changed form is written as a copy under a new name.
    string? ProcessForm(string name, PdfDictionary? resources, int depth)
    {
        var xobjects = resources?.Elements.GetDictionary("/XObject");
        var form = xobjects?.Elements.GetDictionary(name);
        if (form?.Stream is null || form.Elements.GetName("/Subtype") != "/Form") return null;

        byte[] before = form.Stream.UnfilteredValue;
        int first = _sequence;
        byte[] after = Process(before, form.Elements.GetDictionary("/Resources") ?? resources, depth + 1);
        if (_sequence == first || before.AsSpan().SequenceEqual(after)) return null;

        var copy = Copy(form);
        foreach (string key in new[] { "/Length", "/Filter", "/DecodeParms" }) copy.Elements.Remove(key);
        copy.CreateStream(after);
        doc.Internals.AddObject(copy);
        string newName = $"/TrFm{PdfInternals.GetObjectID(copy).ObjectNumber}x{_formCount++}";
        xobjects!.Elements[newName] = copy.Reference;
        return newName + " Do";
    }

    static bool IsSpace(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;
    static bool IsDelimiter(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']'
        or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    internal static bool NextToken(byte[] s, ref int p, out int start, out bool isOperator)
    {
        isOperator = false;
        while (p < s.Length)
        {
            if (IsSpace(s[p])) p++;
            else if (s[p] == '%') while (p < s.Length && s[p] is not (10 or 13)) p++;
            else break;
        }
        start = p;
        if (p >= s.Length) return false;

        switch ((char)s[p])
        {
            case '(': SkipString(s, ref p); return true;
            case '<' when p + 1 < s.Length && s[p + 1] == '<': SkipNested(s, ref p); return true;
            case '<': while (p < s.Length && s[p] != '>') p++; p = Math.Min(p + 1, s.Length); return true;
            case '[': SkipNested(s, ref p); return true;
            case '/': p++; SkipRegular(s, ref p); return true;
        }
        if (IsDelimiter(s[p])) { p++; return true; } // stray delimiter in a damaged file
        SkipRegular(s, ref p);
        char c = (char)s[start];
        isOperator = !(char.IsAsciiDigit(c) || c is '+' or '-' or '.')
            && Encoding.Latin1.GetString(s, start, p - start) is not ("true" or "false" or "null");
        return true;
    }

    static void SkipRegular(byte[] s, ref int p) { while (p < s.Length && !IsSpace(s[p]) && !IsDelimiter(s[p])) p++; }

    static void SkipString(byte[] s, ref int p)
    {
        int depth = 0;
        for (; p < s.Length; p++)
        {
            if (s[p] == '\\') p++;
            else if (s[p] == '(') depth++;
            else if (s[p] == ')' && --depth == 0) { p++; return; }
        }
        p = s.Length;
    }

    static void SkipNested(byte[] s, ref int p)
    {
        int depth = 0;
        while (p < s.Length)
        {
            if (s[p] == '(') { SkipString(s, ref p); continue; }
            bool pair = p + 1 < s.Length && s[p] == s[p + 1];
            if (s[p] == '[') { depth++; p++; }
            else if (s[p] == ']') { depth--; p++; }
            else if (s[p] == '<' && pair) { depth++; p += 2; }
            else if (s[p] == '<') { while (p < s.Length && s[p] != '>') p++; p++; }
            else if (s[p] == '>' && pair) { depth--; p += 2; }
            else p++;
            if (depth <= 0) return;
        }
        p = Math.Min(p, s.Length);
    }

    static void SkipInlineImage(byte[] s, ref int p)
    {
        while (p + 2 < s.Length && !(s[p] == 'I' && s[p + 1] == 'D' && IsSpace(s[p + 2]) && IsSpace(s[p - 1]))) p++;
        for (p += 3; p + 1 < s.Length; p++)
            if (s[p] == 'E' && s[p + 1] == 'I' && IsSpace(s[p - 1]) && (p + 2 >= s.Length || IsSpace(s[p + 2])))
            { p += 2; return; }
        p = s.Length;
    }
}
