using HomeTracker.Platform.Core.DateExtraction;
using HomeTracker.Platform.Core.Vision;

namespace HomeTracker.Platform.Core.LabelCapture;

/// <param name="RawText">Everything that was read, for troubleshooting and for other parsers (e.g. FSSAI licence numbers).</param>
public sealed record LabelReading(LabelDateResult Dates, string RawText);

/// <summary>Everything read from one photo of a pack.</summary>
/// <param name="Barcode">A valid retail product code, or null.</param>
/// <param name="NameGuess">The most prominent words on the pack, usually the brand or product name; may be wrong.</param>
public sealed record PackReading(string? Barcode, string? NameGuess, LabelDateResult Dates, string RawText);

/// <summary>
/// Turns photos of a pack into data: the product barcode, and the expiry information printed on it.
/// Platform-independent; the photo itself is read by the shared readers in Core.Vision (Android: Google ML Kit).
/// </summary>
public sealed class LabelReader(IBarcodeScanner barcodes, ITextRecognizer text, LabelDateExtractor extractor)
{
    public async Task<LabelReading> ReadDatesAsync(byte[] photo, CancellationToken cancellationToken = default)
    {
        var reading = await text.ReadTextAsync(photo, cancellationToken);
        return new LabelReading(extractor.Extract(reading), reading);
    }

    /// <summary>Reads the barcode, the product name and any printed dates from one photo.</summary>
    public async Task<PackReading> ReadPackAsync(byte[] photo, CancellationToken cancellationToken = default)
    {
        var barcode = await ReadProductBarcodeAsync(photo, cancellationToken);
        var reading = await text.ReadWordsAsync(photo, cancellationToken);
        return new PackReading(barcode, ProductNameGuesser.Guess(reading.Lines ?? []), extractor.Extract(reading.Text), reading.Text);
    }

    /// <returns>The first valid retail product code in the photo, or null.</returns>
    public async Task<string?> ReadProductBarcodeAsync(byte[] photo, CancellationToken cancellationToken = default)
    {
        var found = await barcodes.ScanAsync(photo, cancellationToken);
        return found
            .Where(b => b.IsProductCode)
            .Select(b => b.Value.Trim())
            .FirstOrDefault(IsValidProductCode);
    }

    /// <summary>
    /// True for an 8, 12, 13 or 14 digit GTIN with a correct check digit. Rejects misreads before
    /// they are looked up or saved.
    /// </summary>
    public static bool IsValidProductCode(string code)
    {
        if (code.Length is not (8 or 12 or 13 or 14) || !code.All(char.IsAsciiDigit))
        {
            return false;
        }

        // GTIN check digit: from the right (excluding the check digit), weights alternate 3, 1, 3, 1...
        var sum = 0;
        for (var i = code.Length - 2; i >= 0; i--)
        {
            var weight = (code.Length - 2 - i) % 2 == 0 ? 3 : 1;
            sum += (code[i] - '0') * weight;
        }

        var check = (10 - (sum % 10)) % 10;
        return check == code[^1] - '0';
    }
}
