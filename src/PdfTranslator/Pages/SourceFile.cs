using PdfSharp.Pdf.IO;
using SkiaSharp;
using UglyToad.PdfPig;

namespace PdfTranslator;

/// <summary>Turns every accepted file into the bytes of a PDF that can be changed.</summary>
static class SourceFile
{
    public static async Task<byte[]> ReadAsync(string path, CancellationToken ct) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => FromHeader(await File.ReadAllBytesAsync(path, ct)),
        ".png" or ".jpg" or ".jpeg" or ".webp" => ImageToPdf(path),
        var ext => throw new TranslationException($"Unsupported file type '{ext}'. Supported: pdf, png, jpg, webp."),
    };

    /// Mail programs and scanners sometimes write a few lines before the PDF starts. Viewers skip them; not every library does.
    static byte[] FromHeader(byte[] file)
    {
        int at = file.AsSpan(0, Math.Min(file.Length, 1024)).IndexOf("%PDF-"u8);
        return at > 0 ? file[at..] : file;
    }

    /// A PDF can forbid changes. Only its owner password lifts that.
    public static byte[] Unlock(byte[] source, string? password)
    {
        bool locked;
        try { using var pdf = PdfDocument.Open(source); locked = pdf.IsEncrypted; }
        catch (UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException) { locked = true; }
        catch (UglyToad.PdfPig.Core.PdfDocumentFormatException e) { throw new TranslationException($"This file is damaged or not a PDF: {e.Message}"); }
        if (!locked) return source;
        try
        {
            using var doc = string.IsNullOrEmpty(password) ? PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Modify)
                : PdfReader.Open(new MemoryStream(source), password, PdfDocumentOpenMode.Modify);
            doc.SecurityHandler.SetEncryptionToNoneAndResetPasswords();
            using var open = new MemoryStream();
            doc.Save(open, false);
            return open.ToArray();
        }
        catch (PdfReaderException)
        {
            throw new TranslationException(string.IsNullOrEmpty(password)
                ? "This PDF is protected against changes. Set PDF_PASSWORD to its owner (permission) password, or ask its author for an unprotected copy."
                : "PDF_PASSWORD is not the owner (permission) password of this PDF.");
        }
    }

    static byte[] ImageToPdf(string path)
    {
        using var image = SKImage.FromEncodedData(path) ?? throw new TranslationException($"Cannot read image: {path}");
        float scale = 842f / Math.Max(image.Width, image.Height); // long edge of A4
        using var ms = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(ms))
        {
            doc.BeginPage(image.Width * scale, image.Height * scale)
                .DrawImage(image, new SKRect(0, 0, image.Width * scale, image.Height * scale), new SKSamplingOptions(SKFilterMode.Linear));
            doc.EndPage();
            doc.Close();
        }
        return ms.ToArray();
    }
}
