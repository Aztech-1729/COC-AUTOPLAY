using CocAutoplay.Vision;
using OpenCvSharp;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class VisionPhase2Tests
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

    private static Mat CreatePatternTemplate(int width = 24, int height = 20)
    {
        var tmpl = new Mat(height, width, MatType.CV_8UC3, new Scalar(30, 30, 30));
        Cv2.Rectangle(tmpl, new Rect(2, 2, width - 4, height - 4), new Scalar(40, 210, 60), thickness: -1);
        Cv2.Circle(tmpl, new Point(width / 2, height / 2), 5, new Scalar(240, 240, 240), thickness: -1);
        Cv2.Line(tmpl, new Point(2, 2), new Point(width - 3, height - 3), new Scalar(20, 40, 220), thickness: 2);
        return tmpl;
    }

    private static Mat CreateAlternatePatternTemplate(int width = 24, int height = 20)
    {
        var tmpl = new Mat(height, width, MatType.CV_8UC3, new Scalar(15, 25, 45));
        Cv2.Rectangle(tmpl, new Rect(1, 1, width - 2, height - 2), new Scalar(230, 120, 20), thickness: 2);
        Cv2.Line(tmpl, new Point(width - 3, 2), new Point(2, height - 3), new Scalar(40, 240, 250), thickness: 3);
        return tmpl;
    }

    private static void Stamp(Mat canvas, Mat patch, int topLeftX, int topLeftY)
    {
        using var roi = new Mat(canvas, new Rect(topLeftX, topLeftY, patch.Cols, patch.Rows));
        patch.CopyTo(roi);
    }

    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), $"coc-vision-p2-{Guid.NewGuid():N}");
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

    [Fact]
    public void TemplateMatcher_Find_ExactHitReturnsCenterCoordinates()
    {
        string dir = CreateTempDir();
        try
        {
            using Mat tmpl = CreatePatternTemplate(24, 20);
            Directory.CreateDirectory(Path.Combine(dir, "buttons"));
            Cv2.ImWrite(Path.Combine(dir, "buttons", "attack.png"), tmpl);

            using var screen = new Mat(160, 220, MatType.CV_8UC3, new Scalar(10, 10, 10));
            Stamp(screen, tmpl, topLeftX: 80, topLeftY: 60);

            using var matcher = new TemplateMatcher(dir);
            Assert.True(matcher.HasTemplate("buttons/attack"));

            TemplateMatch? match = matcher.Find(screen, "buttons/attack", threshold: 0.90);
            Assert.NotNull(match);
            Assert.Equal("buttons/attack", match.Value.Name);
            Assert.Equal(80 + 12, match.Value.X);
            Assert.Equal(60 + 10, match.Value.Y);
            Assert.Equal(24, match.Value.Width);
            Assert.Equal(20, match.Value.Height);
            Assert.True(match.Value.Score >= 0.99);
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void TemplateMatcher_Find_RegionClampingAndTooSmallRoi()
    {
        string dir = CreateTempDir();
        try
        {
            using Mat tmpl = CreatePatternTemplate(24, 20);
            Cv2.ImWrite(Path.Combine(dir, "target.png"), tmpl);

            using var screen = new Mat(120, 160, MatType.CV_8UC3, new Scalar(10, 10, 10));
            Stamp(screen, tmpl, topLeftX: 120, topLeftY: 90);

            using var matcher = new TemplateMatcher(dir);

            // Region extends beyond bottom-right edges: must clamp cleanly and still find target.
            TemplateMatch? clampedHit = matcher.Find(screen, "target", 0.90, new Rect(100, 80, 500, 500));
            Assert.NotNull(clampedHit);
            Assert.Equal(132, clampedHit.Value.X);
            Assert.Equal(100, clampedHit.Value.Y);

            // Negative origin region clamping.
            Assert.Null(matcher.Find(screen, "target", 0.90, new Rect(-50, -50, 100, 100)));

            // ROI smaller than template must return null / empty without throwing.
            Assert.Null(matcher.Find(screen, "target", 0.50, new Rect(120, 90, 10, 10)));
            Assert.Empty(matcher.FindAll(screen, "target", 0.50, new Rect(120, 90, 10, 10)));

            // Completely out-of-bounds or zero-sized region.
            Assert.Null(matcher.Find(screen, "target", 0.50, new Rect(500, 500, 40, 40)));
            Assert.Null(matcher.Find(screen, "target", 0.50, new Rect(10, 10, 0, 20)));
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void TemplateMatcher_MissingTemplateAndTraversal_ReturnNullOrEmpty()
    {
        string dir = CreateTempDir();
        string outside = Path.Combine(Path.GetTempPath(), $"coc-escape-{Guid.NewGuid():N}.png");
        try
        {
            using Mat tmpl = CreatePatternTemplate();
            Cv2.ImWrite(outside, tmpl);
            using var screen = new Mat(100, 100, MatType.CV_8UC3, Scalar.All(0));
            Stamp(screen, tmpl, 10, 10);

            using var matcher = new TemplateMatcher(dir);
            Assert.False(matcher.HasTemplate("does/not/exist"));
            Assert.Null(matcher.Find(screen, "does/not/exist"));
            Assert.Empty(matcher.FindAll(screen, "does/not/exist"));

            string relativeEscape = Path.GetRelativePath(dir, outside);
            Assert.Null(matcher.Find(screen, relativeEscape));
            Assert.Empty(matcher.FindAll(screen, relativeEscape));
        }
        finally
        {
            SafeDeleteDir(dir);
            if (File.Exists(outside)) File.Delete(outside);
        }
    }

    [Fact]
    public void TemplateMatcher_FindAll_DeduplicatesOverlappingHitsAndCapsCount()
    {
        string dir = CreateTempDir();
        try
        {
            using Mat tmpl = CreatePatternTemplate(24, 20);
            Cv2.ImWrite(Path.Combine(dir, "coin.png"), tmpl);

            using var screen = new Mat(160, 240, MatType.CV_8UC3, new Scalar(5, 5, 5));
            Stamp(screen, tmpl, 20, 20);
            Stamp(screen, tmpl, 100, 40);
            Stamp(screen, tmpl, 180, 110);

            using var matcher = new TemplateMatcher(dir);
            IReadOnlyList<TemplateMatch> all = matcher.FindAll(screen, "coin", threshold: 0.85, maxMatches: 10);
            Assert.Equal(3, all.Count);
            Assert.All(all, m => Assert.True(m.Score >= 0.99));

            // Ensure maxMatches caps cleanly.
            IReadOnlyList<TemplateMatch> capped = matcher.FindAll(screen, "coin", threshold: 0.85, maxMatches: 2);
            Assert.Equal(2, capped.Count);
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void TemplateMatcher_FindBestAndFolderVariants_SelectHighestScore()
    {
        string dir = CreateTempDir();
        try
        {
            using Mat tmplA = CreatePatternTemplate(24, 20);
            using Mat tmplB = CreateAlternatePatternTemplate(24, 20);
            Directory.CreateDirectory(Path.Combine(dir, "buttons", "confirm"));
            Cv2.ImWrite(Path.Combine(dir, "buttons", "attack.png"), tmplA);
            Cv2.ImWrite(Path.Combine(dir, "buttons", "confirm", "v1.png"), tmplA);
            Cv2.ImWrite(Path.Combine(dir, "buttons", "confirm", "v2.png"), tmplB);

            using var screen = new Mat(120, 160, MatType.CV_8UC3, new Scalar(0, 0, 0));
            Stamp(screen, tmplB, 50, 40);

            using var matcher = new TemplateMatcher(dir);
            TemplateMatch? best = matcher.FindBest(screen, ["missing", "buttons/attack", "buttons/confirm"], threshold: 0.85);
            Assert.NotNull(best);
            Assert.Equal("buttons/confirm/v2", best.Value.Name);
            Assert.Equal(62, best.Value.X);
            Assert.Equal(50, best.Value.Y);
            Assert.True(best.Value.Score >= 0.99);
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void TemplateMatcher_TransparentBgraTemplate_MatchesAcrossDifferentBackgrounds()
    {
        string dir = CreateTempDir();
        try
        {
            using var tmpl = new Mat(24, 24, MatType.CV_8UC4, new Scalar(0, 0, 0, 0));
            Cv2.Rectangle(tmpl, new Rect(4, 4, 16, 16), new Scalar(30, 220, 240, 255), thickness: -1);
            Cv2.Line(tmpl, new Point(4, 4), new Point(19, 19), new Scalar(20, 40, 220, 255), thickness: 3);
            Cv2.ImWrite(Path.Combine(dir, "cutout.png"), tmpl);

            using var screen = new Mat(100, 100, MatType.CV_8UC3, new Scalar(200, 40, 180));
            // Composite solid pixels of cutout onto purple background.
            int tmplRows = tmpl.Rows;
            int tmplCols = tmpl.Cols;
            for (int y = 0; y < tmplRows; y++)
            {
                for (int x = 0; x < tmplCols; x++)
                {
                    Vec4b px = tmpl.At<Vec4b>(y, x);
                    if (px.Item3 > 0)
                    {
                        screen.Set(30 + y, 40 + x, new Vec3b(px.Item0, px.Item1, px.Item2));
                    }
                }
            }

            using var matcher = new TemplateMatcher(dir);
            TemplateMatch? hit = matcher.Find(screen, "cutout", threshold: 0.95);
            Assert.NotNull(hit);
            Assert.Equal(52, hit.Value.X);
            Assert.Equal(42, hit.Value.Y);
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void TemplateMatcher_Dispose_IsIdempotentAndRejectsFurtherCalls()
    {
        string dir = CreateTempDir();
        try
        {
            var matcher = new TemplateMatcher(dir);
            matcher.Dispose();
            matcher.Dispose();

            using var screen = new Mat(32, 32, MatType.CV_8UC3, Scalar.All(0));
            Assert.Throws<ObjectDisposedException>(() => matcher.Find(screen, "anything"));
            Assert.Throws<ObjectDisposedException>(() => matcher.HasTemplate("anything"));
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void TemplateMatcher_ComputeHsvMaskRatio_NeonGreenAndRedWrapAround()
    {
        using var frame = new Mat(100, 100, MatType.CV_8UC3, new Scalar(20, 20, 20));
        // Neon-green swatch matching Season Pass Claim! HSV range (H~60, S=255, V=255 -> BGR=(0, 255, 0)).
        Cv2.Rectangle(frame, new Rect(10, 10, 50, 50), new Scalar(0, 255, 0), thickness: -1);

        double fullRatio = TemplateMatcher.ComputeHsvMaskRatio(
            frame,
            TemplateMatcher.SeasonPassClaimHsvLow,
            TemplateMatcher.SeasonPassClaimHsvHigh);
        Assert.Equal(0.25, fullRatio, precision: 4);

        double roiRatio = TemplateMatcher.ComputeHsvMaskRatio(
            frame,
            TemplateMatcher.SeasonPassClaimHsvLow,
            TemplateMatcher.SeasonPassClaimHsvHigh,
            new Rect(10, 10, 50, 50));
        Assert.Equal(1.0, roiRatio, precision: 4);

        double missRatio = TemplateMatcher.ComputeHsvMaskRatio(
            frame,
            TemplateMatcher.SeasonPassClaimHsvLow,
            TemplateMatcher.SeasonPassClaimHsvHigh,
            new Rect(70, 70, 20, 20));
        Assert.Equal(0.0, missRatio, precision: 4);

        // Red wrap-around badge test: H=0 (BGR=(0, 0, 255)) must match lower=(172,150,150), upper=(8,255,255).
        Cv2.Rectangle(frame, new Rect(70, 10, 20, 50), new Scalar(0, 0, 255), thickness: -1);
        double redRatio = TemplateMatcher.ComputeHsvMaskRatio(
            frame,
            new Scalar(172, 150, 150),
            new Scalar(8, 255, 255),
            new Rect(70, 10, 20, 50));
        Assert.Equal(1.0, redRatio, precision: 4);
    }

    [Fact]
    public void TemplateMatcher_MatchBytes_DecodesPngAndHandlesEmpty()
    {
        using Mat tmpl = CreatePatternTemplate(24, 20);
        using var screen = new Mat(120, 160, MatType.CV_8UC3, new Scalar(15, 15, 15));
        Stamp(screen, tmpl, 44, 38);

        Cv2.ImEncode(".png", screen, out byte[] screenPng);
        Cv2.ImEncode(".png", tmpl, out byte[] tmplPng);

        TemplateMatch? hit = TemplateMatcher.MatchBytes(screenPng, tmplPng, "inline_btn", threshold: 0.90);
        Assert.NotNull(hit);
        Assert.Equal("inline_btn", hit.Value.Name);
        Assert.Equal(56, hit.Value.X);
        Assert.Equal(48, hit.Value.Y);
        Assert.True(hit.Value.Score >= 0.99);

        Assert.Null(TemplateMatcher.MatchBytes([], tmplPng, "inline_btn"));
        Assert.Null(TemplateMatcher.MatchBytes(screenPng, [], "inline_btn"));
    }

    [Theory]
    [InlineData("1 234 567", 1_234_567L)]
    [InlineData("1,234,567", 1_234_567L)]
    [InlineData("1.234.567", 1_234_567L)]
    [InlineData("1\u00A0234\u202F567", 1_234_567L)]
    [InlineData("12.5k", 12_500L)]
    [InlineData("12.5K", 12_500L)]
    [InlineData("12,5k", 12_500L)]
    [InlineData("1,500k", 1_500_000L)]
    [InlineData("9.2M", 9_200_000L)]
    [InlineData("9.2m", 9_200_000L)]
    [InlineData("1.5B", 1_500_000_000L)]
    [InlineData("2B", 2_000_000_000L)]
    [InlineData("1O 234", 10_234L)]
    [InlineData("l23 456", 123_456L)]
    [InlineData("I,2OO", 1_200L)]
    [InlineData("5S0", 550L)]
    [InlineData("B00 000", 800_000L)]
    [InlineData("0", 0L)]
    [InlineData("+42 000", 42_000L)]
    [InlineData("999!", 999L)]
    public void LootDigitReader_ParseLootText_ParsesValidAndOcrQuirks(string raw, long expected)
    {
        Assert.Equal(expected, LootDigitReader.ParseLootText(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("OK")]
    [InlineData("SO")]
    [InlineData("-500")]
    [InlineData("12.5")]
    [InlineData("12abc")]
    [InlineData("99999999999999999999999999")]
    public void LootDigitReader_ParseLootText_RejectsInvalidInputs(string? raw)
    {
        Assert.Null(LootDigitReader.ParseLootText(raw));
    }

    [Fact]
    public void LootDigitReader_StripPadding_TrimsBordersAndHandlesBlank()
    {
        using var padded = new Mat(24, 20, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(padded, new Rect(5, 4, 8, 12), Scalar.All(255), thickness: -1);

        using Mat trimmed = LootDigitReader.StripPadding(padded);
        Assert.Equal(8, trimmed.Cols);
        Assert.Equal(12, trimmed.Rows);

        using var blank = new Mat(10, 10, MatType.CV_8UC1, Scalar.All(0));
        using Mat emptyTrimmed = LootDigitReader.StripPadding(blank);
        Assert.True(emptyTrimmed.Empty());
    }

    [Fact]
    public void LootDigitReader_ReadDigitsFromTemplates_ReadsSyntheticAndRepoLootGlyphs()
    {
        string? root = FindRepoRoot();
        string? lootFontDir = root is null ? null : Path.Combine(root, "templates", "fonts", "loot");

        if (lootFontDir is not null && Directory.Exists(lootFontDir))
        {
            IReadOnlyList<GlyphTemplate> glyphs = LootDigitReader.LoadGlyphTemplates(lootFontDir);
            try
            {
                Assert.NotEmpty(glyphs);
                char[] sequence = ['1', '5', '8', '2', '0', '9'];
                var selected = sequence.Select(ch => glyphs.First(g => g.Character == ch)).ToArray();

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

                Assert.Equal("158209", LootDigitReader.ReadDigitsFromTemplates(maskCanvas, glyphs, isBinaryMask: true));
                Assert.Equal(158_209L, LootDigitReader.ReadLootFromTemplates(maskCanvas, glyphs, isBinaryMask: true));

                // Also verify BGR white-text HSV segmentation path.
                using var bgrCanvas = new Mat();
                Cv2.CvtColor(maskCanvas, bgrCanvas, ColorConversionCodes.GRAY2BGR);
                Assert.Equal("158209", LootDigitReader.ReadDigitsFromTemplates(bgrCanvas, glyphs, isBinaryMask: false));
            }
            finally
            {
                foreach (GlyphTemplate g in glyphs)
                {
                    g.Dispose();
                }
            }
        }
        else
        {
            // Synthetic fallback if templates folder is unavailable.
            using var one = new Mat(16, 4, MatType.CV_8UC1, Scalar.All(255));
            using var zero = new Mat(16, 12, MatType.CV_8UC1, Scalar.All(255));
            Cv2.Rectangle(zero, new Rect(3, 3, 6, 10), Scalar.All(0), thickness: -1);

            var dict = new Dictionary<char, Mat> { ['1'] = one, ['0'] = zero };
            using var canvas = new Mat(28, 40, MatType.CV_8UC1, Scalar.All(0));
            using (var r1 = new Mat(canvas, new Rect(4, 6, 4, 16))) one.CopyTo(r1);
            using (var r2 = new Mat(canvas, new Rect(14, 6, 12, 16))) zero.CopyTo(r2);

            Assert.Equal("10", LootDigitReader.ReadDigitsFromTemplates(canvas, dict, isBinaryMask: true));
        }
    }

    [Fact]
    public void OnnxDetector_DisposeAndFailedRun_PreserveSafeSessionState()
    {
        string? root = FindRepoRoot();
        if (root is null)
        {
            return;
        }

        string assetsDir = Path.Combine(root, "farmbot", "assets");
        string modelPath = Path.Combine(assetsDir, "v5_640.onnx");
        if (!File.Exists(modelPath))
        {
            return;
        }

        OnnxDetector? detector = null;
        try
        {
            detector = OnnxDetector.FromVision52(assetsDir, preferDirectMl: true, verifySha256: true);
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or InvalidOperationException)
        {
            return;
        }

        try
        {
            // Calling RunRaw with invalid tensor shape must NOT leave _session disposed or unusable.
            Assert.ThrowsAny<Exception>(() => detector.RunRaw(new float[16], [1, 1, 4, 4]));

            float[] valid = new float[1 * 3 * 480 * 640];
            (_, int[] dims) = detector.RunRaw(valid, [1, 3, 480, 640]);
            Assert.Equal([1, 64, 4800], dims);
        }
        finally
        {
            // Double Dispose must be idempotent, and RunRaw afterward must throw ObjectDisposedException.
            detector.Dispose();
            detector.Dispose();
        }

        Assert.Throws<ObjectDisposedException>(() => detector.RunRaw(new float[1 * 3 * 480 * 640], [1, 3, 480, 640]));
    }
}
