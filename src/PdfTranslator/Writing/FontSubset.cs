using System.Runtime.InteropServices;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace PdfTranslator;

/// Skia embeds whole fonts, about 0.4 MB each. This keeps only the letters that are used.
static class FontSubset
{
    public static MemoryStream Apply(MemoryStream overlay)
    {
        try
        {
            using var doc = PdfReader.Open(new MemoryStream(overlay.ToArray()), PdfDocumentOpenMode.Modify);
            var used = new Dictionary<PdfDictionary, HashSet<uint>>();
            foreach (var page in doc.Pages.Cast<PdfPage>()) Collect(ContentStripper.Content(page), page.Elements.GetDictionary("/Resources"), used);
            foreach (var form in doc.Internals.GetAllObjects().OfType<PdfDictionary>().Where(d => Name(d, "/Subtype") == "/Form" && d.Stream != null))
                Collect(form.Stream!.UnfilteredValue, form.Elements.GetDictionary("/Resources"), used);

            // Several fonts can share one font file.
            var files = new Dictionary<PdfDictionary, HashSet<uint>>();
            foreach (var (font, glyphs) in used)
            {
                if (Name(font, "/Encoding") != "/Identity-H" || font.Elements.GetArray("/DescendantFonts")?.Elements.GetDictionary(0) is not { } child) continue;
                if (child.Elements["/CIDToGIDMap"] != null && Name(child, "/CIDToGIDMap") != "/Identity") continue;
                if (child.Elements.GetDictionary("/FontDescriptor")?.Elements.GetDictionary("/FontFile2") is not { Stream: not null } file) continue;
                if (!files.TryGetValue(file, out var all)) files[file] = all = [];
                all.UnionWith(glyphs);
            }
            foreach (var (file, glyphs) in files)
            {
                byte[] whole = file.Stream!.UnfilteredValue;
                if (Subset(whole, glyphs) is not { Length: > 0 } small || small.Length >= whole.Length) continue;
                file.Stream.Value = new PdfSharp.Pdf.Filters.FlateDecode().Encode(small);
                file.Elements.SetName("/Filter", "/FlateDecode");
                file.Elements.Remove("/DecodeParms");
                file.Elements.SetInteger("/Length1", small.Length);
                file.Elements.SetInteger("/Length", file.Stream.Value.Length);
            }
            var result = new MemoryStream();
            doc.Save(result, false);
            return result;
        }
        catch (Exception e) when (e is not OutOfMemoryException) // for example no subset function in the library of this platform
        {
            return overlay; // a larger file, but a correct one
        }
    }

    static string? Name(PdfDictionary d, string key) => (d.Elements[key] is PdfReference r ? r.Value : d.Elements[key]) switch { PdfName n => n.Value, _ => null };

    static void Collect(byte[] content, PdfDictionary? resources, Dictionary<PdfDictionary, HashSet<uint>> used)
    {
        var fonts = resources?.Elements.GetDictionary("/Font");
        if (fonts == null) return;
        HashSet<uint>? glyphs = null;
        string name = "";
        for (int p = 0; ContentStripper.NextToken(content, ref p, out int start, out bool isOperator);)
        {
            char c = (char)content[start];
            if (c == '/') name = Encoding.Latin1.GetString(content, start, p - start);
            else if (isOperator && Encoding.Latin1.GetString(content, start, p - start) == "Tf")
                glyphs = fonts.Elements.GetDictionary(name) is { } font ? used.TryGetValue(font, out var known) ? known : used[font] = [] : null;
            else if (glyphs != null && c == '[')
                for (int q = start + 1; q < p - 1 && ContentStripper.NextToken(content, ref q, out int from, out _);) Add(content.AsSpan(from, q - from), glyphs);
            else if (glyphs != null) Add(content.AsSpan(start, p - start), glyphs);
        }
    }

    /// Each glyph is two bytes, written as <hex> or as a (string).
    static void Add(ReadOnlySpan<byte> token, HashSet<uint> glyphs)
    {
        var bytes = new List<byte>();
        if (token.Length > 1 && token[0] == '<' && token[1] != '<')
        {
            string hex = string.Concat(Encoding.Latin1.GetString(token).Where(char.IsAsciiHexDigit));
            if (hex.Length % 2 == 1) hex += "0";
            bytes.AddRange(Convert.FromHexString(hex));
        }
        else if (token.Length > 1 && token[0] == '(')
            for (int i = 1; i < token.Length - 1; i++)
            {
                if (token[i] != '\\') { bytes.Add(token[i]); continue; }
                char c = (char)token[++i];
                if (c is >= '0' and <= '7')
                {
                    int value = c - '0';
                    for (int n = 0; n < 2 && token[i + 1] is >= (byte)'0' and <= (byte)'7'; n++) value = value * 8 + token[++i] - '0';
                    bytes.Add((byte)value);
                }
                else if (c is '\r' or '\n') { if (c == '\r' && token[i + 1] == '\n') i++; }
                else bytes.Add((byte)(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', _ => c }));
            }
        for (int i = 0; i + 1 < bytes.Count; i += 2) glyphs.Add((uint)(bytes[i] << 8 | bytes[i + 1]));
    }

    const string Lib = "libHarfBuzzSharp";
    [DllImport(Lib)] static extern IntPtr hb_blob_create(IntPtr data, uint length, int mode, IntPtr user, IntPtr destroy);
    [DllImport(Lib)] static extern void hb_blob_destroy(IntPtr blob);
    [DllImport(Lib)] static extern IntPtr hb_blob_get_data(IntPtr blob, out uint length);
    [DllImport(Lib)] static extern IntPtr hb_face_create(IntPtr blob, uint index);
    [DllImport(Lib)] static extern void hb_face_destroy(IntPtr face);
    [DllImport(Lib)] static extern IntPtr hb_face_reference_blob(IntPtr face);
    [DllImport(Lib)] static extern void hb_set_add(IntPtr set, uint value);
    [DllImport(Lib)] static extern IntPtr hb_subset_input_create_or_fail();
    [DllImport(Lib)] static extern void hb_subset_input_destroy(IntPtr input);
    [DllImport(Lib)] static extern IntPtr hb_subset_input_glyph_set(IntPtr input);
    [DllImport(Lib)] static extern IntPtr hb_subset_input_set(IntPtr input, int type);
    [DllImport(Lib)] static extern void hb_subset_input_set_flags(IntPtr input, uint flags);
    [DllImport(Lib)] static extern IntPtr hb_subset_or_fail(IntPtr face, IntPtr input);

    static byte[]? Subset(byte[] font, HashSet<uint> glyphs)
    {
        const int duplicate = 0, dropTables = 3;
        const uint keepIds = 0x2, notdefOutline = 0x40, noLayoutClosure = 0x200;
        IntPtr data = Marshal.AllocHGlobal(font.Length), blob = 0, face = 0, input = 0, small = 0, result = 0;
        try
        {
            Marshal.Copy(font, 0, data, font.Length);
            blob = hb_blob_create(data, (uint)font.Length, duplicate, 0, 0);
            face = hb_face_create(blob, 0);
            input = hb_subset_input_create_or_fail();
            if (input == 0) return null;
            hb_subset_input_set_flags(input, keepIds | notdefOutline | noLayoutClosure);
            IntPtr set = hb_subset_input_glyph_set(input);
            hb_set_add(set, 0);
            foreach (uint g in glyphs) hb_set_add(set, g);
            // A PDF viewer does not need the tables for shaping.
            foreach (string tag in new[] { "GSUB", "GPOS", "GDEF", "kern", "morx", "mort", "DSIG" })
                hb_set_add(hb_subset_input_set(input, dropTables), (uint)(tag[0] << 24 | tag[1] << 16 | tag[2] << 8 | tag[3]));
            small = hb_subset_or_fail(face, input);
            if (small == 0) return null;
            result = hb_face_reference_blob(small);
            IntPtr bytes = hb_blob_get_data(result, out uint length);
            var copy = new byte[length];
            Marshal.Copy(bytes, copy, 0, (int)length);
            return copy;
        }
        finally
        {
            if (result != 0) hb_blob_destroy(result);
            if (small != 0) hb_face_destroy(small);
            if (input != 0) hb_subset_input_destroy(input);
            if (face != 0) hb_face_destroy(face);
            if (blob != 0) hb_blob_destroy(blob);
            Marshal.FreeHGlobal(data);
        }
    }
}
