using CocAutoplay.Vision;
using OpenCvSharp;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class VisionPhase4Tests
{
    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), $"coc-vision-p4-{Guid.NewGuid():N}");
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

    private static Mat CreatePatternTemplate(int width = 28, int height = 24, byte tweak = 0)
    {
        var tmpl = new Mat(height, width, MatType.CV_8UC3, new Scalar(25, 30, 35));
        Cv2.Rectangle(tmpl, new Rect(2, 2, width - 4, height - 4), new Scalar(45, 200, 70), thickness: -1);
        Cv2.Circle(tmpl, new Point(width / 2, height / 2), 6, new Scalar(235, 235, 235), thickness: -1);
        Cv2.Line(tmpl, new Point(2, 2), new Point(width - 3, height - 3), new Scalar(20, 40, 225), thickness: 2);
        if (tweak != 0)
        {
            // Small 2x2 corner perturbation keeps CCoeffNormed score high (> 0.985) while strictly < 1.0.
            Cv2.Rectangle(tmpl, new Rect(0, 0, 2, 2), new Scalar(tweak, tweak, tweak), thickness: -1);
        }

        return tmpl;
    }

    private static void Stamp(Mat canvas, Mat patch, int topLeftX, int topLeftY)
    {
        using var roi = new Mat(canvas, new Rect(topLeftX, topLeftY, patch.Cols, patch.Rows));
        patch.CopyTo(roi);
    }

    [Fact]
    public void TemplateMatcher_ConcurrentFindFindAllFindBestAndHsv_AreThreadSafe()
    {
        string dir = CreateTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "variants"));
            using Mat tmplBgr = CreatePatternTemplate(28, 24);
            using Mat tmplGray = new();
            Cv2.CvtColor(tmplBgr, tmplGray, ColorConversionCodes.BGR2GRAY);
            using var tmplBgra = new Mat(24, 24, MatType.CV_8UC4, new Scalar(0, 0, 0, 0));
            Cv2.Rectangle(tmplBgra, new Rect(4, 4, 16, 16), new Scalar(30, 220, 240, 255), thickness: -1);
            Cv2.Line(tmplBgra, new Point(4, 4), new Point(19, 19), new Scalar(20, 40, 220, 255), thickness: 3);

            Cv2.ImWrite(Path.Combine(dir, "variants", "v1.png"), tmplBgr);
            Cv2.ImWrite(Path.Combine(dir, "gray.png"), tmplGray);
            Cv2.ImWrite(Path.Combine(dir, "cutout.png"), tmplBgra);

            using var matcher = new TemplateMatcher(dir);

            Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, worker =>
            {
                using var screen = new Mat(240, 260, MatType.CV_8UC3, new Scalar(18, 18, 18));
                int x1 = 20 + (worker * 10);
                int y1 = 20 + (worker * 8);
                Stamp(screen, tmplBgr, x1, y1);
                Stamp(screen, tmplBgr, x1 + 90, y1 + 50);

                // Neon-green swatch and red wrap-around swatch placed well below both stamped templates.
                Cv2.Rectangle(screen, new Rect(0, 200, 130, 40), new Scalar(0, 255, 0), thickness: -1);
                Cv2.Rectangle(screen, new Rect(130, 200, 130, 40), new Scalar(0, 0, 255), thickness: -1);

                for (int i = 0; i < 25; i++)
                {
                    TemplateMatch? hit = matcher.Find(screen, "variants/v1", threshold: 0.90);
                    Assert.NotNull(hit);
                    Assert.True(hit.Value.Score >= 0.99);

                    IReadOnlyList<TemplateMatch> all = matcher.FindAll(screen, "variants/v1", threshold: 0.90, maxMatches: 5);
                    Assert.Equal(2, all.Count);

                    TemplateMatch? best = matcher.FindBest(screen, ["missing", "variants"], threshold: 0.90);
                    Assert.NotNull(best);
                    Assert.Equal("variants/v1", best.Value.Name);

                    TemplateMatch? roiHit = matcher.Find(screen, "variants/v1", threshold: 0.90, region: new Rect(x1 - 5, y1 - 5, 45, 45));
                    Assert.NotNull(roiHit);
                    Assert.Equal(x1 + 14, roiHit.Value.X);
                    Assert.Equal(y1 + 12, roiHit.Value.Y);

                    double green = TemplateMatcher.ComputeHsvMaskRatio(
                        screen,
                        TemplateMatcher.SeasonPassClaimHsvLow,
                        TemplateMatcher.SeasonPassClaimHsvHigh,
                        new Rect(0, 200, 130, 40));
                    Assert.Equal(1.0, green, precision: 4);

                    double red = TemplateMatcher.ComputeHsvMaskRatio(
                        screen,
                        new Scalar(172, 150, 150),
                        new Scalar(8, 255, 255),
                        new Rect(0, 200, 260, 40));
                    Assert.Equal(0.5, red, precision: 4);
                }
            });
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task TemplateMatcher_ConcurrentReloadAndDispose_DoNotCrashOrCorrupt()
    {
        string dir = CreateTempDir();
        try
        {
            string tmplPath = Path.Combine(dir, "btn.png");
            using Mat tmplA = CreatePatternTemplate(24, 20);
            Cv2.ImWrite(tmplPath, tmplA);

            using var screen = new Mat(100, 140, MatType.CV_8UC3, new Scalar(10, 10, 10));
            Stamp(screen, tmplA, 30, 30);

            using var matcher = new TemplateMatcher(dir);
            using var cts = new CancellationTokenSource();

            Task writer = Task.Run(() =>
            {
                int tick = 0;
                while (!cts.IsCancellationRequested)
                {
                    tick++;
                    try
                    {
                        File.SetLastWriteTimeUtc(tmplPath, DateTime.UtcNow.AddSeconds(tick));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Windows can briefly deny metadata updates while Cv2.ImRead holds the file open.
                    }

                    Thread.Yield();
                }
            });

            try
            {
                Parallel.For(0, 4, _ =>
                {
                    for (int i = 0; i < 20; i++)
                    {
                        TemplateMatch? hit = matcher.Find(screen, "btn", threshold: 0.85);
                        Assert.NotNull(hit);
                        Assert.Equal(42, hit.Value.X);
                        Assert.Equal(40, hit.Value.Y);
                    }
                });
            }
            finally
            {
                cts.Cancel();
                await writer;
            }
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void TemplateMatcher_FindBest_EarlyExitSkipsRemainingVariants()
    {
        string dir = CreateTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "variants"));
            using Mat exact = CreatePatternTemplate(28, 24, tweak: 0);
            using Mat nearExact = CreatePatternTemplate(28, 24, tweak: 190);
            Cv2.ImWrite(Path.Combine(dir, "variants", "v1.png"), nearExact);
            Cv2.ImWrite(Path.Combine(dir, "variants", "v2.png"), exact);

            using var screen = new Mat(120, 160, MatType.CV_8UC3, new Scalar(12, 12, 12));
            Stamp(screen, exact, 50, 40);

            using var matcher = new TemplateMatcher(dir);

            TemplateMatch? v1Only = matcher.Find(screen, "variants/v1", threshold: 0.85);
            Assert.NotNull(v1Only);
            Assert.InRange(v1Only.Value.Score, TemplateMatcher.DefaultEarlyExitScore, 0.9999);

            // Default earlyExitScore (0.985) returns v1 immediately without scanning v2.
            TemplateMatch? early = matcher.FindBest(screen, ["variants"], threshold: 0.85);
            Assert.NotNull(early);
            Assert.Equal("variants/v1", early.Value.Name);

            // Disabling early exit (> 1.0) scans all variants and picks exact v2.
            TemplateMatch? exhaustive = matcher.FindBest(screen, ["variants"], threshold: 0.85, region: null, earlyExitScore: 1.01);
            Assert.NotNull(exhaustive);
            Assert.Equal("variants/v2", exhaustive.Value.Name);
            Assert.True(exhaustive.Value.Score > early.Value.Score);

            // Early exit must never bypass threshold (v1 is < 0.9999; v2 is 1.0 < 1.0001).
            Assert.Null(matcher.FindBest(screen, ["variants/v1"], threshold: 0.9999, region: null, earlyExitScore: 0.50));
            Assert.Null(matcher.FindBest(screen, ["variants"], threshold: 1.0001, region: null, earlyExitScore: 0.50));
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void TemplateMatcher_ComputeHsvMaskRatio_ChannelTransitionsAndDisjointWrapAround()
    {
        // Exercise BGRA, GRAY, and BGR inputs sequentially on the same thread to verify scratch buffer reuse.
        using var bgra = new Mat(40, 40, MatType.CV_8UC4, new Scalar(0, 255, 0, 255));
        double bgraRatio = TemplateMatcher.ComputeHsvMaskRatio(
            bgra,
            TemplateMatcher.SeasonPassClaimHsvLow,
            TemplateMatcher.SeasonPassClaimHsvHigh);
        Assert.Equal(1.0, bgraRatio, precision: 4);

        using var gray = new Mat(40, 40, MatType.CV_8UC1, Scalar.All(128));
        double grayRatio = TemplateMatcher.ComputeHsvMaskRatio(
            gray,
            TemplateMatcher.SeasonPassClaimHsvLow,
            TemplateMatcher.SeasonPassClaimHsvHigh);
        Assert.Equal(0.0, grayRatio, precision: 4);

        // 3 equal vertical bands: H=175 (high red), H=5 (low red), H=60 (green).
        using var bgr = new Mat(30, 90, MatType.CV_8UC3, Scalar.All(0));
        using var hsvSrc = new Mat(30, 90, MatType.CV_8UC3, Scalar.All(0));
        Cv2.Rectangle(hsvSrc, new Rect(0, 0, 30, 30), new Scalar(175, 220, 220), thickness: -1);
        Cv2.Rectangle(hsvSrc, new Rect(30, 0, 30, 30), new Scalar(5, 220, 220), thickness: -1);
        Cv2.Rectangle(hsvSrc, new Rect(60, 0, 30, 30), new Scalar(60, 220, 220), thickness: -1);
        Cv2.CvtColor(hsvSrc, bgr, ColorConversionCodes.HSV2BGR);

        double wrapRatio = TemplateMatcher.ComputeHsvMaskRatio(
            bgr,
            new Scalar(172, 150, 150),
            new Scalar(8, 255, 255));
        Assert.Equal(2.0 / 3.0, wrapRatio, precision: 4);
    }

    [Fact]
    public void TemplateMatcher_Find_FlatTemplateHandlesNonFiniteScoresCleanly()
    {
        string dir = CreateTempDir();
        try
        {
            using var flat = new Mat(16, 16, MatType.CV_8UC3, new Scalar(100, 100, 100));
            Cv2.ImWrite(Path.Combine(dir, "flat.png"), flat);
            using var screen = new Mat(64, 64, MatType.CV_8UC3, new Scalar(100, 100, 100));

            using var matcher = new TemplateMatcher(dir);
            // Must not throw or return NaN/Infinity regardless of OpenCV's zero-variance output.
            TemplateMatch? match = matcher.Find(screen, "flat", threshold: 0.90);
            if (match is not null)
            {
                Assert.True(double.IsFinite(match.Value.Score));
            }
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Theory]
    [InlineData("+1 234 567", 1_234_567L)]
    [InlineData("1\u00A0234\u202F567!!!", 1_234_567L)]
    [InlineData("1'234_567", 1_234_567L)]
    [InlineData("1.2345k", 1_235L)]
    [InlineData("1.2344k", 1_234L)]
    [InlineData("1,234,567.89k", 1_234_567_890L)]
    [InlineData("1.234.567,50M", 1_234_567_500_000L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("lO2_3S5|Z", 102_355_12L)]
    [InlineData("1.5B:", 1_500_000_000L)]
    [InlineData("2b;", 2_000_000_000L)]
    [InlineData("  +9,25m! ", 9_250_000L)]
    public void LootDigitReader_ParseLootText_SpanEdgeCasesValid(string raw, long expected)
    {
        Assert.Equal(expected, LootDigitReader.ParseLootText(raw));
    }

    [Theory]
    [InlineData("\u2212500")]
    [InlineData("+")]
    [InlineData("k")]
    [InlineData("M")]
    [InlineData("B")]
    [InlineData("!!!")]
    [InlineData("OOB")]
    [InlineData("lS")]
    [InlineData("9223372036854775808")]
    [InlineData("99999999999999999999M")]
    [InlineData("1234,567.5k")]
    [InlineData("1.234,567k")]
    [InlineData("12,")]
    [InlineData("12.")]
    public void LootDigitReader_ParseLootText_SpanEdgeCasesRejected(string raw)
    {
        Assert.Null(LootDigitReader.ParseLootText(raw));
    }

    [Fact]
    public void LootDigitReader_ParseLootText_LongTokenUsesPooledBufferCorrectly()
    {
        string longValid = "1" + new string('_', 80) + "234k";
        Assert.Equal(1_234_000L, LootDigitReader.ParseLootText(longValid));

        string longGrouped = "12" + new string(' ', 70) + ",345,678";
        Assert.Equal(12_345_678L, LootDigitReader.ParseLootText(longGrouped));

        string longInvalid = "1" + new string('0', 80) + "..5k";
        Assert.Null(LootDigitReader.ParseLootText(longInvalid));
    }

    [Fact]
    public void LootDigitReader_ParseLootText_ZeroHeapAllocationForShortTokens()
    {
        string[] samples =
        [
            "1,234,567",
            "1.234.567",
            "12.5k",
            "1.234,50M",
            "1O 234",
            "12..5k",
            "1,234..5k",
            "OK",
        ];

        // Warm up JIT / static metadata.
        foreach (string s in samples)
        {
            _ = LootDigitReader.ParseLootText(s);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++)
        {
            foreach (string s in samples)
            {
                _ = LootDigitReader.ParseLootText(s);
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void BasePlanner_SinglePassPlanAttack_MatchesReferenceScoresAndIsDeterministic()
    {
        Detection[] detections =
        [
            new(38, "Town Hall", "Town Hall", 0.94f, BoundingBox.FromCenterSize(300, 200, 70, 70), Level: 16),
            new(38, "Town Hall", "TH13", 0.40f, BoundingBox.FromCenterSize(320, 210, 60, 60), Level: 13),
            new(0, "Eagle Artillery", "Eagle Artillery", 0.91f, BoundingBox.FromCenterSize(260, 180, 60, 60)),
            new(23, "Inferno Tower", "Inferno Tower", 0.85f, BoundingBox.FromCenterSize(950, 180, 45, 45)),
            new(29, "Air Sweeper", "Air Sweeper", 0.10f, BoundingBox.FromCenterSize(200, 560, 35, 35)),
            new(30, "Air Defense", "Air Defense", 0.88f, BoundingBox.FromCenterSize(1400, -40, 40, 40)),
            new(44, "X-Bow", "X-Bow", 0.77f, BoundingBox.FromCenterSize(640, 360, 40, 40)),
            new(20, "Gold Mine", "Gold Mine", 0.80f, BoundingBox.FromCenterSize(100, 100, 35, 35)),
            new(55, "Spell Tower", "Spell Tower", 0.72f, BoundingBox.FromCenterSize(500, 500, 40, 40)),
            new(99, "CustomProp", "  Custom_Prop  ", 0.99f, BoundingBox.FromCenterSize(10, 10, 20, 20)),
        ];

        SweeperArc[] arcs =
        [
            new(CenterX: 640f, CenterY: 360f, FacingAngleDegrees: 45f, HalfAngleDegrees: 45f),
            new(CenterX: 0.15f * 1280f, CenterY: 0.15f * 720f, FacingAngleDegrees: 0f, HalfAngleDegrees: 30f),
        ];

        AttackPlan first = BasePlanner.PlanAttack(detections, 1280, 720, sweeperArcs: arcs);
        AttackPlan second = BasePlanner.PlanAttack(detections, 1280, 720, sweeperArcs: arcs);
        BaseScanSummary summary = BasePlanner.Summarize(detections);

        Assert.Equal(first.EntryCorner, second.EntryCorner);
        Assert.Equal(first.Rationale, second.Rationale);
        foreach (string corner in new[] { "nw", "ne", "sw", "se" })
        {
            Assert.Equal(first.CornerThreatScores[corner], second.CornerThreatScores[corner]);
        }

        Assert.Equal(summary.TownHallCount, first.Summary.TownHallCount);
        Assert.Equal(16, first.Summary.TownHallLevel);
        Assert.Equal(summary.AirDefenseCount, first.Summary.AirDefenseCount);
        Assert.Equal(summary.AirSweeperCount, first.Summary.AirSweeperCount);
        Assert.Equal(summary.InfernoCount, first.Summary.InfernoCount);
        Assert.Equal(summary.EagleCount, first.Summary.EagleCount);
        Assert.Equal(summary.XBowCount, first.Summary.XBowCount);
        Assert.Equal(summary.CollectorCount, first.Summary.CollectorCount);
        Assert.Equal(summary.TotalDetections, first.Summary.TotalDetections);
        Assert.Equal(1, first.Summary.CountsByLabel["custom_prop"]);

        // Reference 4-pass computation to guarantee exact numerical parity.
        var weights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["eagle"] = 5.0,
            ["townhall"] = 4.7,
            ["inferno"] = 4.2,
            ["ad"] = 3.8,
            ["airsweeper"] = 3.6,
            ["spell_tower"] = 3.4,
            ["xbow"] = 2.4,
        };
        (string Name, float X, float Y)[] corners = [("nw", 0.15f, 0.15f), ("ne", 0.85f, 0.15f), ("sw", 0.15f, 0.85f), ("se", 0.85f, 0.85f)];
        foreach ((string name, float cx, float cy) in corners)
        {
            double expected = 0.0;
            foreach (Detection det in detections)
            {
                string key = det.Label.Trim().ToLowerInvariant() switch
                {
                    "th13" or "town hall" => "townhall",
                    "air defense" => "ad",
                    "air sweeper" => "airsweeper",
                    "inferno tower" => "inferno",
                    "eagle artillery" => "eagle",
                    "x-bow" => "xbow",
                    "spell tower" => "spell_tower",
                    var other => other,
                };
                if (!weights.TryGetValue(key, out double w)) continue;
                double nx = Math.Clamp(det.CenterX / 1280, 0.0, 1.0);
                double ny = Math.Clamp(det.CenterY / 720, 0.0, 1.0);
                double dist = Math.Sqrt(((nx - cx) * (nx - cx)) + ((ny - cy) * (ny - cy)));
                double prox = 1.0 / (dist + 0.25);
                double conf = Math.Clamp(det.Confidence, 0.25f, 1.0f);
                expected += w * conf * prox;
                if (key == "airsweeper") expected += 2.5 * conf * prox;
            }

            foreach (SweeperArc arc in arcs)
            {
                double sx = Math.Clamp(arc.CenterX / 1280, 0.0, 1.0);
                double sy = Math.Clamp(arc.CenterY / 720, 0.0, 1.0);
                double dx = cx - sx;
                double dy = cy - sy;
                double len = Math.Sqrt((dx * dx) + (dy * dy));
                if (len < 1e-6) { expected += 8.0; continue; }
                double rad = arc.FacingAngleDegrees * Math.PI / 180.0;
                double dot = ((dx / len) * Math.Cos(rad)) + ((dy / len) * Math.Sin(rad));
                if (dot >= Math.Cos(arc.HalfAngleDegrees * Math.PI / 180.0)) expected += 8.0 * dot;
            }

            Assert.Equal(Math.Round(expected, 4), first.CornerThreatScores[name]);
        }
    }

    [Fact]
    public void BasePlanner_EstimateCornerThreat_ValidatesInputsAndAvoidsDoubleCounting()
    {
        BaseScanSummary empty = BasePlanner.Summarize([]);
        Assert.Equal(0.0, BasePlanner.EstimateCornerThreat(empty, "nw"));
        Assert.Equal(0.0, BasePlanner.EstimateCornerThreat(empty, "SE"));

        Detection[] detections =
        [
            new(38, "Town Hall", "Town Hall", 0.9f, BoundingBox.FromCenterSize(640, 360, 70, 70), Level: 15),
            new(0, "Eagle Artillery", "eagle", 0.9f, BoundingBox.FromCenterSize(600, 340, 60, 60)),
            new(29, "Air Sweeper", "airsweeper", 0.9f, BoundingBox.FromCenterSize(620, 360, 35, 35)),
            new(10, "Wizard Tower", "wizztower", 0.8f, BoundingBox.FromCenterSize(500, 300, 40, 40)),
        ];
        BaseScanSummary summary = BasePlanner.Summarize(detections);
        double nw = BasePlanner.EstimateCornerThreat(summary, " nw ");
        double se = BasePlanner.EstimateCornerThreat(summary, "se");
        Assert.Equal(nw, se);

        double expectedWeight = 4.7 + 5.0 + 3.6 + 2.5 + 1.6;
        double expected = Math.Round(expectedWeight / (Math.Sqrt((0.35 * 0.35) + (0.35 * 0.35)) + 0.25), 4);
        Assert.Equal(expected, nw);

        Assert.Throws<ArgumentNullException>(() => BasePlanner.EstimateCornerThreat(null!, "nw"));
        Assert.Throws<ArgumentException>(() => BasePlanner.EstimateCornerThreat(summary, "center"));
        Assert.Throws<ArgumentException>(() => BasePlanner.EstimateCornerThreat(summary, "  "));
    }
}
