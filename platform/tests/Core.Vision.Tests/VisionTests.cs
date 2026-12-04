namespace HomeTracker.Platform.Core.Vision.Tests;

public class VisionTests
{
    [Theory]
    [InlineData(BarcodeFormat.Ean13, true)]
    [InlineData(BarcodeFormat.Ean8, true)]
    [InlineData(BarcodeFormat.UpcA, true)]
    [InlineData(BarcodeFormat.UpcE, true)]
    [InlineData(BarcodeFormat.QrCode, false)]
    [InlineData(BarcodeFormat.Pdf417, false)]
    [InlineData(BarcodeFormat.Other, false)]
    public void Only_shop_codes_count_as_product_codes(BarcodeFormat format, bool expected) =>
        Assert.Equal(expected, new Barcode(format, "8901234567890").IsProductCode);

    [Fact]
    public void Lines_and_words_know_their_size()
    {
        var line = new LayoutLine("AMUL TONED MILK", 10, 20, 210, 60);
        Assert.Equal((200d, 40d), (line.Width, line.Height));
        var word = new LayoutWord("MILK", 150, 20, 210, 60);
        Assert.Equal(40d, word.CenterY);
        Assert.Equal(0.01, new LayoutWord("·", 0, 5, 1, 5).Height); // never zero: used to divide
    }

    [Fact]
    public async Task A_reader_without_positions_still_gives_the_text()
    {
        ITextRecognizer reader = new TextOnly();
        var read = await reader.ReadWordsAsync([1, 2, 3]);
        Assert.Equal("Best before 02/12/2026", read.Text);
        Assert.Empty(read.Words);
    }

    private sealed class TextOnly : ITextRecognizer
    {
        public Task<string> ReadTextAsync(byte[] image, CancellationToken cancellationToken = default) => Task.FromResult("Best before 02/12/2026");
    }
}
