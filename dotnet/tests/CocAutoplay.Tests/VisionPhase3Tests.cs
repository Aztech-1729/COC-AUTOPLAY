using CocAutoplay.Vision;
using OpenCvSharp;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class VisionPhase3Tests
{
    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "farmbot", "assets", "vision52.json")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), $"coc-vision-p3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void SafeDeleteDir(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static (Mat Zero, Mat One) CreateSyntheticGlyphs()
    {
        var one = new Mat(18, 6, MatType.CV_8UC1, Scalar.All(255));

        var zero = new Mat(18, 12, MatType.CV_8UC1, Scalar.All(255));
        Cv2.Rectangle(zero, new Rect(3, 3, 6, 12), Scalar.All(0), thickness: -1);

        return (zero, one);
    }

    [Theory]
    [InlineData("123..456")]
    [InlineData("1.2.3")]
    [InlineData("12..5k")]
    [InlineData("1.2.3k")]
    [InlineData("1.234.5k")]
    [InlineData("1..234")]
    [InlineData("12.34.567")]
    [InlineData("123.")]
    [InlineData(".123")]
    [InlineData("12.k")]
    [InlineData("12,k")]
    [InlineData("1,,234")]
    [InlineData("1,2,3")]
    [InlineData("1,2,3k")]
    [InlineData("1,.5k")]
    [InlineData("1.,5k")]
    [InlineData("1.234,567")]
    [InlineData("1,234..5k")]
    [InlineData("1.2,3k")]
    public void LootDigitReader_ParseLootText_RejectsMalformedDuplicateAndMultipleSeparators(string raw)
    {
        Assert.Null(LootDigitReader.ParseLootText(raw));
    }

    [Theory]
    [InlineData("1.234.567", 1_234_567L)]
    [InlineData("1,234,567", 1_234_567L)]
    [InlineData("1.234.567k", 1_234_567_000L)]
    [InlineData("1,234,567k", 1_234_567_000L)]
    [InlineData("1,234.5k", 1_234_500L)]
    [InlineData("1.234,50M", 1_234_500_000L)]
    [InlineData("12.5k", 12_500L)]
    public void LootDigitReader_ParseLootText_AcceptsValidGroupedAndSuffixFormats(string raw, long expected)
    {
        Assert.Equal(expected, LootDigitReader.ParseLootText(raw));
    }

    [Fact]
    public async Task TemplateOcrEngine_SyntheticGlyphPngs_RecognizesMatAndPngBytes()
    {
        string dir = CreateTempDir();
        try
        {
            (Mat zero, Mat one) = CreateSyntheticGlyphs();
            using (zero)
            using (one)
            {
                Cv2.ImWrite(Path.Combine(dir, "0.png"), zero);
                Cv2.ImWrite(Path.Combine(dir, "1.png"), one);

                using var canvas = new Mat(30, 56, MatType.CV_8UC1, Scalar.All(0));
                using (var r1 = new Mat(canvas, new Rect(6, 6, one.Cols, one.Rows))) one.CopyTo(r1);
                using (var r2 = new Mat(canvas, new Rect(18, 6, zero.Cols, zero.Rows))) zero.CopyTo(r2);
                using (var r3 = new Mat(canvas, new Rect(36, 6, one.Cols, one.Rows))) one.CopyTo(r3);

                Cv2.ImEncode(".png", canvas, out byte[] maskPng);

                using var bgrCanvas = new Mat();
                Cv2.CvtColor(canvas, bgrCanvas, ColorConversionCodes.GRAY2BGR);
                Cv2.ImEncode(".png", bgrCanvas, out byte[] bgrPng);

                using var engine = new TemplateOcrEngine(dir);
                Assert.True(engine.IsAvailable);
                Assert.Equal(2, engine.TemplateCount);
                Assert.Equal("TemplateGlyphOCR", engine.EngineName);

                OcrResult matResult = engine.Recognize(canvas, isBinaryMask: true);
                Assert.True(matResult.Success);
                Assert.Equal("101", matResult.Text);
                Assert.Equal(engine.EngineName, matResult.EngineName);

                OcrResult maskPngResult = await engine.RecognizeAsync(maskPng);
                Assert.True(maskPngResult.Success);
                Assert.Equal("101", maskPngResult.Text);

                OcrResult bgrPngResult = await engine.RecognizeAsync(bgrPng);
                Assert.True(bgrPngResult.Success);
                Assert.Equal("101", bgrPngResult.Text);
            }
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task TemplateOcrEngine_RealRepoLootTemplates_RecognizesDigitsWhenPresent()
    {
        string? root = FindRepoRoot();
        string? lootFontDir = root is null ? null : Path.Combine(root, "templates", "fonts", "loot");
        if (lootFontDir is null || !Directory.Exists(lootFontDir))
        {
            return;
        }

        IReadOnlyList<GlyphTemplate> glyphs = LootDigitReader.LoadGlyphTemplates(lootFontDir);
        try
        {
            Assert.NotEmpty(glyphs);
            char[] sequence = ['1', '5', '8', '2', '0', '9'];
            GlyphTemplate[] selected = sequence.Select(ch => glyphs.First(g => g.Character == ch)).ToArray();

            int totalWidth = selected.Sum(g => g.Mask.Cols) + (sequence.Length + 1) * 6;
            int maxHeight = selected.Max(g => g.Mask.Rows) + 12;

            using var maskCanvas = new Mat(maxHeight, totalWidth, MatType.CV_8UC1, Scalar.All(0));
            int x = 6;
            int baselineY = maxHeight - 6;
            foreach (GlyphTemplate glyph in selected)
            {
                int y = baselineY - glyph.Mask.Rows;
                using var roi = new Mat(maskCanvas, new Rect(x, y, glyph.Mask.Cols, glyph.Mask.Rows));
                glyph.Mask.CopyTo(roi);
                x += glyph.Mask.Cols + 6;
            }

            using var bgrCanvas = new Mat();
            Cv2.CvtColor(maskCanvas, bgrCanvas, ColorConversionCodes.GRAY2BGR);
            Cv2.ImEncode(".png", bgrCanvas, out byte[] pngBytes);

            using var engine = new TemplateOcrEngine(lootFontDir);
            Assert.True(engine.IsAvailable);
            Assert.Equal(glyphs.Count, engine.TemplateCount);

            OcrResult matResult = engine.Recognize(bgrCanvas);
            Assert.True(matResult.Success);
            Assert.Equal("158209", matResult.Text);

            OcrResult asyncResult = await engine.RecognizeAsync(pngBytes);
            Assert.True(asyncResult.Success);
            Assert.Equal("158209", asyncResult.Text);
            Assert.Equal(158_209L, LootDigitReader.ParseLootText(asyncResult.Text));
        }
        finally
        {
            foreach (GlyphTemplate glyph in glyphs)
            {
                glyph.Dispose();
            }
        }
    }

    [Fact]
    public async Task TemplateOcrEngine_MissingOrEmptyFontDirectory_DegradesGracefully()
    {
        string missingDir = Path.Combine(Path.GetTempPath(), $"coc-missing-fonts-{Guid.NewGuid():N}");
        using var missingEngine = new TemplateOcrEngine(missingDir);
        Assert.False(missingEngine.IsAvailable);
        Assert.Equal(0, missingEngine.TemplateCount);

        using var blank = new Mat(20, 20, MatType.CV_8UC1, Scalar.All(0));
        Cv2.ImEncode(".png", blank, out byte[] pngBytes);

        OcrResult missingMatResult = missingEngine.Recognize(blank);
        Assert.False(missingMatResult.Success);
        Assert.Equal(string.Empty, missingMatResult.Text);
        Assert.False(string.IsNullOrWhiteSpace(missingMatResult.ErrorMessage));

        OcrResult missingPngResult = await missingEngine.RecognizeAsync(pngBytes);
        Assert.False(missingPngResult.Success);
        Assert.Equal(string.Empty, missingPngResult.Text);
        Assert.False(string.IsNullOrWhiteSpace(missingPngResult.ErrorMessage));

        using var nullPathEngine = new TemplateOcrEngine(null);
        Assert.False(nullPathEngine.IsAvailable);
        Assert.False((await nullPathEngine.RecognizeAsync(pngBytes)).Success);

        string emptyDir = CreateTempDir();
        try
        {
            using var emptyEngine = new TemplateOcrEngine(emptyDir);
            Assert.False(emptyEngine.IsAvailable);
            Assert.Equal(0, emptyEngine.TemplateCount);
            Assert.False(emptyEngine.Recognize(blank).Success);
        }
        finally
        {
            SafeDeleteDir(emptyDir);
        }
    }

    [Fact]
    public async Task TemplateOcrEngine_EmptyOrInvalidInputs_ReturnFailedOcrResult()
    {
        string dir = CreateTempDir();
        try
        {
            (Mat zero, Mat one) = CreateSyntheticGlyphs();
            using (zero)
            using (one)
            {
                Cv2.ImWrite(Path.Combine(dir, "0.png"), zero);
                Cv2.ImWrite(Path.Combine(dir, "1.png"), one);

                using var engine = new TemplateOcrEngine(dir);
                Assert.True(engine.IsAvailable);

                OcrResult emptyBytes = await engine.RecognizeAsync(ReadOnlyMemory<byte>.Empty);
                Assert.False(emptyBytes.Success);
                Assert.Equal(string.Empty, emptyBytes.Text);
                Assert.False(string.IsNullOrWhiteSpace(emptyBytes.ErrorMessage));

                byte[] garbage = [0x01, 0x02, 0x03, 0x04, 0xFF, 0xFE];
                OcrResult invalidBytes = await engine.RecognizeAsync(garbage);
                Assert.False(invalidBytes.Success);
                Assert.Equal(string.Empty, invalidBytes.Text);
                Assert.False(string.IsNullOrWhiteSpace(invalidBytes.ErrorMessage));

                using var emptyMat = new Mat();
                OcrResult emptyMatResult = engine.Recognize(emptyMat);
                Assert.False(emptyMatResult.Success);
                Assert.Equal(string.Empty, emptyMatResult.Text);
                Assert.False(string.IsNullOrWhiteSpace(emptyMatResult.ErrorMessage));
            }
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task TemplateOcrEngine_Dispose_IsIdempotentAndRejectsFurtherCalls()
    {
        string dir = CreateTempDir();
        try
        {
            (Mat zero, Mat one) = CreateSyntheticGlyphs();
            using (zero)
            using (one)
            {
                Cv2.ImWrite(Path.Combine(dir, "0.png"), zero);
                Cv2.ImWrite(Path.Combine(dir, "1.png"), one);

                var engine = new TemplateOcrEngine(dir);
                Assert.True(engine.IsAvailable);

                engine.Dispose();
                engine.Dispose();

                Assert.False(engine.IsAvailable);
                Assert.Equal(0, engine.TemplateCount);

                using var canvas = new Mat(20, 20, MatType.CV_8UC1, Scalar.All(0));
                Cv2.ImEncode(".png", canvas, out byte[] pngBytes);

                Assert.Throws<ObjectDisposedException>(() => engine.Recognize(canvas));
                await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.RecognizeAsync(pngBytes));
            }
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }
}
