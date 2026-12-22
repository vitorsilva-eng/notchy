using System.Text;
using SkiaSharp;

namespace Notchy.Hub.Modules.Ai;

internal enum AiAttachmentKind { Text, Image, Pdf }

/// <summary>
/// Something the question is about: a dropped file, the clipboard, a screenshot, an e-mail.
/// Images are shrunk to 1568 px on the long side before they leave the PC.
/// </summary>
internal sealed class AiAttachment
{
    private const int MaxImageSide = 1568, MaxTextBytes = 400 * 1024, MaxPdfBytes = 20 * 1024 * 1024;
    private const long MaxImageBytes = 40L * 1024 * 1024;

    private AiAttachment(AiAttachmentKind kind, string name, string mediaType, byte[] bytes, string text)
    {
        Kind = kind; Name = name; MediaType = mediaType; Bytes = bytes; Text = text;
    }

    public AiAttachmentKind Kind { get; }
    public string Name { get; }
    public string MediaType { get; }
    public byte[] Bytes { get; }
    public string Text { get; }

    public string AsTextBlock() => $"<attachment name=\"{Name.Replace('"', '\'')}\">\n{Text}\n</attachment>";

    public static AiAttachment FromText(string name, string text) => new(AiAttachmentKind.Text, name, "text/plain", [], text);

    /// <summary>Reads a file. Throws <see cref="AiException"/> with a message for the user when it cannot be used.</summary>
    public static AiAttachment FromFile(string path)
    {
        string name = Path.GetFileName(path);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new AiException("Só dá para soltar arquivos, não pastas.");
            switch (info.Extension.ToLowerInvariant())
            {
                case ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp":
                    if (info.Length > MaxImageBytes) throw new AiException($"{name}: imagem grande demais (máx. 40 MB).");
                    using (var bmp = SKBitmap.Decode(path))
                        return bmp != null ? FromImage(name, bmp) : throw new AiException($"{name}: não consegui abrir a imagem.");
                case ".pdf":
                    if (info.Length > MaxPdfBytes) throw new AiException($"{name}: PDF grande demais (máx. 20 MB).");
                    return new(AiAttachmentKind.Pdf, name, "application/pdf", File.ReadAllBytes(path), "");
                default:
                    if (info.Length > MaxTextBytes) throw new AiException($"{name}: texto grande demais (máx. 400 KB).");
                    return FromText(name, DecodeText(File.ReadAllBytes(path)) ?? throw new AiException($"{name}: tipo de arquivo não aceito."));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AiException($"{name}: não consegui ler o arquivo.");
        }
    }

    public static AiAttachment FromImage(string name, SKBitmap source)
    {
        float scale = Math.Min(1f, MaxImageSide / (float)Math.Max(source.Width, source.Height));
        SKBitmap? small = null;
        try
        {
            if (scale < 1f)
                small = source.Resize(new SKImageInfo(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale))), SKFilterQuality.High);
            using var image = SKImage.FromBitmap(small ?? source);
            // PNG keeps screen text sharp; a photo that comes out large goes as JPEG.
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            if (png.Size <= 2 * 1024 * 1024) return new(AiAttachmentKind.Image, name, "image/png", png.ToArray(), "");
            using var jpg = image.Encode(SKEncodedImageFormat.Jpeg, 85);
            return new(AiAttachmentKind.Image, name, "image/jpeg", jpg.ToArray(), "");
        }
        finally { small?.Dispose(); }
    }

    /// <summary>UTF-8 (or UTF-16 with a BOM), falling back to Latin-1. Null for binary data.</summary>
    internal static string? DecodeText(byte[] data)
    {
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        if (Array.IndexOf(data, (byte)0) >= 0) return null;
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(data); }
    }
}
