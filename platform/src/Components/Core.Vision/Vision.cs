namespace HomeTracker.Platform.Core.Vision;

/// <summary>
/// Reading photos and PDFs on the phone, shared by every section: Use It Before's pack scanning (barcode, printed
/// dates, product name), bill reading and ticket reading. One set of types for the three apps' readers, which were
/// copies of each other (Android: Google ML Kit, see Device.Vision).
/// </summary>
/// <remarks>Reads printed text from an image.</remarks>
public interface ITextRecognizer
{
    Task<string> ReadTextAsync(byte[] image, CancellationToken cancellationToken = default);

    /// <summary>
    /// The text plus where each word and line sits, so a price can be put on the same row as its product, a ticket
    /// label matched to the value under it, or a pack's biggest text taken as its name. Recognisers that can't give
    /// positions return the text only.
    /// </summary>
    async Task<RecognizedText> ReadWordsAsync(byte[] image, CancellationToken cancellationToken = default) =>
        new(await ReadTextAsync(image, cancellationToken), []);
}

/// <summary>OCR output: the text (line by line) and, when available, each word and each line with its box in image pixels.</summary>
public sealed record RecognizedText(string Text, IReadOnlyList<LayoutWord> Words, IReadOnlyList<LayoutLine>? Lines = null)
{
    public static RecognizedText Empty { get; } = new("", [], []);
}

/// <summary>One word and where it sits on the page (pixels, origin top-left, photo the right way up).</summary>
/// <remarks>Units only need to be consistent within one page: PDF points, image pixels or character cells.</remarks>
public sealed record LayoutWord(string Text, double Left, double Top, double Right, double Bottom, int Page = 0)
{
    public double CenterX => (Left + Right) / 2;

    public double CenterY => (Top + Bottom) / 2;

    /// <summary>Average width of one character: the yardstick for "is this gap a space or a new column?".</summary>
    public double CharWidth => Math.Max((Right - Left) / Math.Max(Text.Length, 1), 0.01);

    public double Height => Math.Max(Bottom - Top, 0.01);
}

/// <summary>One printed line and where it sits (pixels, origin top-left). Its height tells big print from small.</summary>
public sealed record LayoutLine(string Text, double Left, double Top, double Right, double Bottom)
{
    public double Width => Math.Max(Right - Left, 0);

    public double Height => Math.Max(Bottom - Top, 0);
}

public enum BarcodeFormat
{
    Unknown = 0,
    Pdf417,
    Aztec,
    QrCode,
    DataMatrix,
    Code128,
    Other,

    // Shop product codes, printed on packs (Use It Before looks products up by them).
    Ean13,
    Ean8,
    UpcA,
    UpcE,
}

public sealed record Barcode(BarcodeFormat Format, string Value)
{
    /// <summary>A retail product code (EAN-13, EAN-8, UPC-A, UPC-E), as printed on a pack.</summary>
    public bool IsProductCode => Format is BarcodeFormat.Ean13 or BarcodeFormat.Ean8 or BarcodeFormat.UpcA or BarcodeFormat.UpcE;
}

/// <summary>Finds barcodes in an image: pack codes, boarding passes, ticket codes, group invite QR codes.</summary>
public interface IBarcodeScanner
{
    Task<IReadOnlyList<Barcode>> ScanAsync(byte[] image, CancellationToken cancellationToken = default);
}

/// <summary>Renders PDF pages to images (Android: PdfRenderer, sandboxed by the OS), for bills and tickets shared as PDF.</summary>
public interface IPdfRasterizer
{
    Task<IReadOnlyList<byte[]>> RenderPagesAsync(byte[] pdf, int maxPages, CancellationToken cancellationToken = default);

    /// <summary>How many pages the PDF has (throws for a password-protected one).</summary>
    int PageCount(byte[] pdf);
}
