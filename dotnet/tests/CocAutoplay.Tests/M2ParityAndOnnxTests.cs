using System.Diagnostics;
using System.Text;
using CocAutoplay.Adb;
using CocAutoplay.App.Services;
using CocAutoplay.Core;
using CocAutoplay.Engine;
using CocAutoplay.Vision;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace CocAutoplay.Tests;

public sealed class M2ParityAndOnnxTests(ITestOutputHelper output) : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private string CreateTempDir(string prefix = "coc-m2-test")
    {
        string path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "farmbot")) &&
                Directory.Exists(Path.Combine(dir.FullName, "dotnet")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private static string? FindModelPath(string fileName)
    {
        string? root = FindRepoRoot();
        if (root is null)
        {
            return null;
        }

        string assetsCandidate = Path.Combine(root, "farmbot", "assets", fileName);
        if (File.Exists(assetsCandidate))
        {
            return assetsCandidate;
        }

        string modelsCandidate = Path.Combine(root, "models", fileName);
        return File.Exists(modelsCandidate) ? modelsCandidate : null;
    }

    private sealed class MockAdbRunner(Func<IReadOnlyList<string>, AdbCommandResult> handler) : IAdbRunner
    {
        public Task<AdbCommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(handler(arguments));
        }
    }

    private sealed class FakeClock(double initial = 100.0)
    {
        public double Now { get; set; } = initial;
        public double Read() => Now;
    }

    private static GameSession CreateSession(FakeClock? clock = null)
    {
        var runner = new MockAdbRunner(_ => new AdbCommandResult(
            0,
            Encoding.UTF8.GetBytes($"  mCurrentFocus=Window{{1234 u0 {CoreConstants.DefaultGamePackage}/com.example.MainActivity}}\n"),
            string.Empty));
        var device = new AdbDevice("127.0.0.1:5555", "adb.exe", runner, 15037, killDelay: TimeSpan.Zero, startDelay: TimeSpan.Zero);
        return new GameSession(
            device: device,
            frameStream: new AdbScreencapStream(device),
            watcher: new FrameWatcher(package: CoreConstants.DefaultGamePackage),
            gamePackage: CoreConstants.DefaultGamePackage,
            farmName: "m2_parity_farm",
            accountName: "Tester",
            frontCheckInterval: TimeSpan.FromSeconds(3),
            restartStopDelay: TimeSpan.Zero,
            clock: (clock ?? new FakeClock()).Read,
            ownsResources: false);
    }

    private static Mat CreateDistinctPatch(int width, int height, byte seed = 10)
    {
        var mat = new Mat(height, width, MatType.CV_8UC3, new Scalar(25, 35, 45));
        Cv2.Rectangle(mat, new Rect(2, 2, Math.Max(4, width - 4), Math.Max(4, height - 4)), new Scalar(40 + seed, 190, 80), -1);
        Cv2.Line(mat, new Point(1, 1), new Point(width - 2, height - 2), new Scalar(220, 30 + seed, 240), 2);
        Cv2.Circle(mat, new Point(width / 2, height / 2), Math.Max(2, Math.Min(width, height) / 4), new Scalar(250, 250, 250), -1);
        return mat;
    }

    private static void Stamp(Mat canvas, Mat patch, int topLeftX, int topLeftY)
    {
        using var roi = new Mat(canvas, new Rect(topLeftX, topLeftY, patch.Cols, patch.Rows));
        patch.CopyTo(roi);
    }

    private static byte[] EncodeScreen(int width, int height, Action<Mat>? draw = null)
    {
        using var screen = new Mat(height, width, MatType.CV_8UC3, new Scalar(16, 20, 24));
        draw?.Invoke(screen);
        Cv2.ImEncode(".png", screen, out byte[] png);
        return png;
    }

    // ---------------------------------------------------------------------
    // 1. UpgradeConfig.IsHeroOnly / HeroNames + AttackConfig.Cookbook & ProfileLoader
    // ---------------------------------------------------------------------

    [Fact]
    public void UpgradeConfig_HeroNames_ContainsAllSixHomeHeroesCaseInsensitively()
    {
        string[] expected =
        [
            "Barbarian King",
            "Archer Queen",
            "Grand Warden",
            "Royal Champion",
            "Minion Prince",
            "Dragon Duke",
        ];

        Assert.Equal(6, UpgradeConfig.HeroNames.Count);
        foreach (string hero in expected)
        {
            Assert.Contains(hero, UpgradeConfig.HeroNames);
            Assert.Contains(hero.ToLowerInvariant(), UpgradeConfig.HeroNames);
        }
    }

    [Theory]
    [MemberData(nameof(IsHeroOnlyCases))]
    public void UpgradeConfig_IsHeroOnly_EvaluatesAllCases(
        bool enabled,
        bool buildings,
        bool heroes,
        string[]? only,
        bool expected)
    {
        var cfg = new UpgradeConfig(
            Enabled: enabled,
            Buildings: buildings,
            Heroes: heroes,
            Only: only);

        Assert.Equal(expected, cfg.IsHeroOnly);
    }

    public static IEnumerable<object?[]> IsHeroOnlyCases()
    {
        yield return [false, false, true, null, false];
        yield return [false, true, false, new[] { "Barbarian King" }, false];
        yield return [true, false, true, null, true];
        // Abrar-style config: buildings=true, heroes=false, only=heroes list
        yield return [true, true, false, new[] { "Barbarian King", "Royal Champion", "Minion Prince" }, true];
        yield return [true, true, false, new[] { "  dragon duke  ", "ARCHER QUEEN" }, true];
        // Mixed hero + building
        yield return [true, true, true, new[] { "Barbarian King", "Cannon" }, false];
        // Whitespace entry inside Only
        yield return [true, true, false, new[] { "Barbarian King", "   " }, false];
        // Empty Only with Buildings=true
        yield return [true, true, true, Array.Empty<string>(), false];
    }

    [Fact]
    public void ProfileLoader_ParsesCookbookAndSanitizesSides()
    {
        const string toml = """
            [profiles]
            active = "Rehaan"

            [upgrade]
            enabled = true
            buildings = true
            heroes = false
            only = ["Barbarian King", "Royal Champion", "Minion Prince"]

            [attack]
            cookbook = "Sneaky Farm"
            sides = [" nw ", "", "   ", "se "]
            """;

        var profile = ProfileLoader.Parse(toml);

        Assert.True(profile.EffectiveUpgrade.IsHeroOnly);
        Assert.Equal("Sneaky Farm", profile.EffectiveAttack.Cookbook);
        Assert.Equal(["nw", "se"], profile.EffectiveAttack.Sides);
        Assert.Equal(["nw", "se"], profile.EffectiveAttack.EffectiveSides);

        var blankSidesProfile = ProfileLoader.Parse("""
            [attack]
            sides = ["  ", ""]
            """);
        Assert.Equal(string.Empty, blankSidesProfile.EffectiveAttack.Cookbook);
        Assert.Equal(AttackConfig.DefaultSides, blankSidesProfile.EffectiveAttack.EffectiveSides);
    }

    // ---------------------------------------------------------------------
    // 2. AccountExtrasReader.Load trimming / whitespace-only -> null
    // ---------------------------------------------------------------------

    [Fact]
    public void AccountExtrasReader_Load_TrimsAndNullsWhitespaceDetails()
    {
        string dir = CreateTempDir("coc-extras-trim");
        const string json = """
            {
              "helpers": [
                { "name": "  Builder's Apprentice  ", "status": " Ready ", "detail": "  1h boost available  " },
                { "name": "Alchemist", "status": "Locked", "detail": "   \t\n  " }
              ],
              "alerts": [
                { "severity": " warn ", "title": "  Snow: ON in Settings ", "detail": "  Turn Snow OFF  " },
                { "severity": "info", "title": "Empty Detail", "detail": "   " }
              ]
            }
            """;

        File.WriteAllText(Path.Combine(dir, AccountExtrasReader.FileName), json);
        var extras = AccountExtrasReader.Load(dir);

        Assert.NotNull(extras);
        Assert.Equal(2, extras.EffectiveHelpers.Count);
        Assert.Equal("1h boost available", extras.EffectiveHelpers[0].Detail);
        Assert.Null(extras.EffectiveHelpers[1].Detail);

        Assert.Equal(2, extras.EffectiveAlerts.Count);
        Assert.Equal("warn", extras.EffectiveAlerts[0].Severity);
        Assert.Equal("Snow: ON in Settings", extras.EffectiveAlerts[0].Title);
        Assert.Equal("Turn Snow OFF", extras.EffectiveAlerts[0].Detail);
        Assert.Null(extras.EffectiveAlerts[1].Detail);
    }

    // ---------------------------------------------------------------------
    // 3. OnnxDetector: ResizeMode, DirectStretch Preprocess/Decode, Live Smoke
    // ---------------------------------------------------------------------

    [Fact]
    public void OnnxDetector_PreprocessDirectStretch_Matches640x480RgbPlanarStretch()
    {
        // 860x672 asymmetrical quadrants: top-left blue, top-right green, bottom-left red, bottom-right gray
        using var frame = new Mat(672, 860, MatType.CV_8UC3, new Scalar(0, 0, 0));
        Cv2.Rectangle(frame, new Rect(0, 0, 430, 336), new Scalar(200, 10, 20), -1);     // BGR: B=200, G=10, R=20
        Cv2.Rectangle(frame, new Rect(430, 0, 430, 336), new Scalar(15, 220, 30), -1);   // BGR: B=15, G=220, R=30
        Cv2.Rectangle(frame, new Rect(0, 336, 430, 336), new Scalar(25, 40, 240), -1);   // BGR: B=25, G=40, R=240
        Cv2.Rectangle(frame, new Rect(430, 336, 430, 336), new Scalar(114, 114, 114), -1);

        float[] tensor = OnnxDetector.PreprocessDirectStretch(frame, 640, 480);

        int plane = 640 * 480;
        Assert.Equal(plane * 3, tensor.Length);

        // Top-left interior pixel (row 10, col 10): RGB = (20, 10, 200) / 255 -> no 114 letterbox bar!
        int tl = (10 * 640) + 10;
        Assert.Equal(20f / 255f, tensor[tl], precision: 4);
        Assert.Equal(10f / 255f, tensor[plane + tl], precision: 4);
        Assert.Equal(200f / 255f, tensor[(2 * plane) + tl], precision: 4);

        // Top-right interior pixel (row 10, col 630): RGB = (30, 220, 15) / 255
        int tr = (10 * 640) + 630;
        Assert.Equal(30f / 255f, tensor[tr], precision: 4);
        Assert.Equal(220f / 255f, tensor[plane + tr], precision: 4);
        Assert.Equal(15f / 255f, tensor[(2 * plane) + tr], precision: 4);

        // Bottom-left interior pixel (row 470, col 10): RGB = (240, 40, 25) / 255
        int bl = (470 * 640) + 10;
        Assert.Equal(240f / 255f, tensor[bl], precision: 4);
        Assert.Equal(40f / 255f, tensor[plane + bl], precision: 4);
        Assert.Equal(25f / 255f, tensor[(2 * plane) + bl], precision: 4);
    }

    [Fact]
    public void OnnxDetector_UnscaleAndDecodeDirectStretch_Maps640x480ToSourceExact()
    {
        var modelBox = new BoundingBox(160f, 120f, 480f, 360f);
        var unscaled = OnnxDetector.UnscaleDirectStretch(modelBox, 640, 480, 860, 672);

        Assert.Equal(160f * 860f / 640f, unscaled.X1, precision: 3);
        Assert.Equal(120f * 672f / 480f, unscaled.Y1, precision: 3);
        Assert.Equal(480f * 860f / 640f, unscaled.X2, precision: 3);
        Assert.Equal(360f * 672f / 480f, unscaled.Y2, precision: 3);

        // Build synthetic [1, 64, 2] YOLO output:
        // Anchor 0: Town Hall (class 38) at cx=320, cy=240, w=64, h=48, conf=0.92
        // Anchor 1: Eagle Artillery (class 0) overlapping at conf=0.50 (suppressed by classAgnostic NMS)
        const int channels = 64;
        const int anchors = 2;
        float[] output = new float[channels * anchors];
        output[0] = 320f;
        output[anchors + 0] = 240f;
        output[(2 * anchors) + 0] = 64f;
        output[(3 * anchors) + 0] = 48f;
        output[((4 + 38) * anchors) + 0] = 0.92f;

        output[1] = 322f;
        output[anchors + 1] = 241f;
        output[(2 * anchors) + 1] = 64f;
        output[(3 * anchors) + 1] = 48f;
        output[(4 * anchors) + 1] = 0.50f;

        string[] classNames = Enumerable.Range(0, 60).Select(i => i == 38 ? "Town Hall" : $"Class_{i}").ToArray();

        IReadOnlyList<Detection> detections = OnnxDetector.DecodeYoloOutputDirectStretch(
            output,
            channels,
            anchors,
            classNames,
            confidenceThreshold: 0.35f,
            inputWidth: 640,
            inputHeight: 480,
            sourceWidth: 860,
            sourceHeight: 672,
            iouThreshold: 0.40f,
            classAgnostic: true);

        Detection det = Assert.Single(detections);
        Assert.Equal(38, det.ClassId);
        Assert.Equal("townhall", det.Label);
        Assert.Equal(0.92f, det.Confidence, precision: 4);
        Assert.Equal(288f * 860f / 640f, det.Box.X1, precision: 3);
        Assert.Equal(216f * 672f / 480f, det.Box.Y1, precision: 3);
        Assert.Equal(352f * 860f / 640f, det.Box.X2, precision: 3);
        Assert.Equal(264f * 672f / 480f, det.Box.Y2, precision: 3);
    }

    [Fact]
    public void OnnxDetector_ModesAndLiveVision52SmokeAndBenchmark()
    {
        string? v5Path = FindModelPath("v5_640.onnx");
        string? visionJson = FindModelPath("vision52.json");
        if (v5Path is null || visionJson is null)
        {
            output.WriteLine("Skipping live v5_640.onnx smoke/benchmark: model or vision52.json not present.");
            return;
        }

        string assetsDir = Path.GetDirectoryName(v5Path)!;

        // Default constructor keeps OnnxResizeMode.Letterbox; FromVision52 defaults to DirectStretch.
        using var letterboxDetector = new OnnxDetector(v5Path, configJsonPath: visionJson, preferDirectMl: false);
        Assert.Equal(OnnxResizeMode.Letterbox, letterboxDetector.ResizeMode);

        using var detector = OnnxDetector.FromVision52(assetsDir, preferDirectMl: true);
        Assert.Equal(OnnxResizeMode.DirectStretch, detector.ResizeMode);
        Assert.Equal(640, detector.InputWidth);
        Assert.Equal(480, detector.InputHeight);
        Assert.Equal(60, detector.ClassNames.Count);

        using var frame = new Mat(672, 860, MatType.CV_8UC3, new Scalar(34, 96, 48));
        Cv2.Rectangle(frame, new Rect(260, 200, 120, 120), new Scalar(60, 140, 210), -1);
        Cv2.Circle(frame, new Point(520, 340), 45, new Scalar(200, 200, 60), -1);

        // Warm-up call
        _ = detector.Detect(frame);

        var sw = Stopwatch.StartNew();
        const int runs = 3;
        IReadOnlyList<Detection> last = [];
        for (int i = 0; i < runs; i++)
        {
            last = detector.Detect(frame);
        }
        sw.Stop();

        double avgMs = sw.Elapsed.TotalMilliseconds / runs;
        output.WriteLine($"v5_640.onnx ({detector.ExecutionProvider}) DirectStretch avg={avgMs:F2} ms, detections={last.Count}");

        Assert.All(last, d =>
        {
            Assert.True(d.Box.IsValid);
            Assert.InRange(d.Box.X1, 0f, 860f);
            Assert.InRange(d.Box.X2, 0f, 860f);
            Assert.InRange(d.Box.Y1, 0f, 672f);
            Assert.InRange(d.Box.Y2, 0f, 672f);
            Assert.True(float.IsFinite(d.Confidence));
        });
    }

    // ---------------------------------------------------------------------
    // 4. CardClassifier & CardBarSlotMapper
    // ---------------------------------------------------------------------

    [Fact]
    public void CardClassifier_ExtractFeatures_MatchesBgr12x10AreaNormalizationAndMinStdClamp()
    {
        // High-variance BGR gradient patch (24x20 -> resized INTER_AREA to 12x10)
        using var highVar = new Mat(20, 24, MatType.CV_8UC3);
        int rows = highVar.Rows;
        int cols = highVar.Cols;
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < cols; x++)
            {
                highVar.Set(y, x, new Vec3b((byte)(x * 10), (byte)(y * 12), (byte)((x + y) * 5)));
            }
        }

        float[] features = CardClassifier.ExtractFeatures(highVar);
        Assert.Equal(CardClassifier.FeatureCount, features.Length);

        // Compute independent reference via OpenCvSharp Resize(Area)
        using var resized = new Mat();
        Cv2.Resize(highVar, resized, new Size(12, 10), 0, 0, InterpolationFlags.Area);
        int n = 12 * 10;
        double meanB = 0, meanG = 0, meanR = 0;
        for (int y = 0; y < 10; y++)
        {
            for (int x = 0; x < 12; x++)
            {
                Vec3b px = resized.At<Vec3b>(y, x);
                meanB += px.Item0;
                meanG += px.Item1;
                meanR += px.Item2;
            }
        }
        meanB /= n;
        meanG /= n;
        meanR /= n;

        double sumSq = 0;
        for (int y = 0; y < 10; y++)
        {
            for (int x = 0; x < 12; x++)
            {
                Vec3b px = resized.At<Vec3b>(y, x);
                double db = px.Item0 - meanB;
                double dg = px.Item1 - meanG;
                double dr = px.Item2 - meanR;
                sumSq += (db * db) + (dg * dg) + (dr * dr);
            }
        }
        float expectedDenom = MathF.Max((float)Math.Sqrt(sumSq / 360.0), CardClassifier.MinStd);

        for (int y = 0; y < 10; y++)
        {
            for (int x = 0; x < 12; x++)
            {
                Vec3b px = resized.At<Vec3b>(y, x);
                int idx = ((y * 12) + x) * 3;
                Assert.Equal((float)(px.Item0 - meanB) / expectedDenom, features[idx], precision: 4);
                Assert.Equal((float)(px.Item1 - meanG) / expectedDenom, features[idx + 1], precision: 4);
                Assert.Equal((float)(px.Item2 - meanR) / expectedDenom, features[idx + 2], precision: 4);
            }
        }

        // Low-variance patch (std < 8.0f) must clamp denominator to MinStd = 8.0f
        using var lowVar = new Mat(20, 24, MatType.CV_8UC3, new Scalar(100, 100, 100));
        Cv2.Rectangle(lowVar, new Rect(0, 0, 12, 20), new Scalar(102, 102, 102), -1);
        float[] lowFeatures = CardClassifier.ExtractFeatures(lowVar);
        Assert.All(lowFeatures, f => Assert.True(float.IsFinite(f) && MathF.Abs(f) <= 0.25f));
    }

    [Theory]
    [InlineData(0.65f, 0.24f, "goblin")]     // exact minScore=0.65, margin > 0.40 in float32
    [InlineData(0.91f, 0.20f, "balloon")]    // comfortable pass
    [InlineData(0.649f, 0.10f, null)]        // below minScore=0.65
    [InlineData(0.80f, 0.41f, null)]         // margin 0.39 < 0.40
    public void CardClassifier_EvaluateLogits_EnforcesScoreAndMarginThresholds(
        float scoreA,
        float scoreB,
        string? expectedLabel)
    {
        string[] labels = ["goblin", "balloon", "archer"];
        float[] logits = expectedLabel == "balloon"
            ? [scoreB, scoreA, -1.0f]
            : [scoreA, scoreB, -1.0f];

        CardClassification? result = CardClassifier.EvaluateLogits(logits, labels);

        if (expectedLabel is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.NotNull(result);
            Assert.Equal(expectedLabel, result.Label);
            Assert.True(result.Score >= 0.65f);
            Assert.True(result.Margin >= 0.40f);
        }

        Assert.Null(CardClassifier.EvaluateLogits([0.95f, float.NaN, 0.1f], labels));
    }

    [Fact]
    public void CardClassifier_LiveModelAndCardBarSlotMapper_Smoke()
    {
        string? cardModelPath = FindModelPath("coc_cards_v4.onnx");
        if (cardModelPath is null)
        {
            output.WriteLine("Skipping live coc_cards_v4.onnx test: model file not present.");
            return;
        }

        string assetsDir = Path.GetDirectoryName(cardModelPath)!;
        using var classifier = CardClassifier.FromAssetsDirectory(assetsDir);
        Assert.True(classifier.Labels.Count >= 2);
        Assert.Equal(CardClassifier.FeatureCount, 360);

        using var patch = CreateDistinctPatch(48, 56, seed: 25);
        float[] logits = classifier.RunLogits(patch);
        Assert.Equal(classifier.Labels.Count, logits.Length);
        Assert.All(logits, v => Assert.True(float.IsFinite(v)));

        // Construct an 860x672 frame with sharp vertical card boundaries in the card bar ROI
        // (cardW ~= round(860 * 91 / 1177) = 66px)
        using var screen = new Mat(672, 860, MatType.CV_8UC3, new Scalar(15, 15, 15));
        Rect band = CardBarSlotMapper.ComputeCardBarRoi(860, 672, includeBottomMargin: false);
        Cv2.Rectangle(screen, new Rect(60, band.Y, 66, band.Height), new Scalar(210, 170, 90), -1);
        Cv2.Rectangle(screen, new Rect(136, band.Y, 66, band.Height), new Scalar(80, 210, 190), -1);

        IReadOnlyList<BattleCardSlot> slots = CardBarSlotMapper.DiscoverCardSlots(
            screen,
            templates: null,
            detector: null,
            includeDefaultFallback: true,
            cardClassifier: classifier);

        Assert.NotEmpty(slots);
        Assert.All(slots, s =>
        {
            Assert.InRange(s.X, 0, 859);
            Assert.InRange(s.Y, 0, 671);
        });
    }

    // ---------------------------------------------------------------------
    // 5. AttackTask.BuildPlan, ScalePoint, ScalePlan, BuildSideWaves
    // ---------------------------------------------------------------------

    [Fact]
    public void AttackTask_Canonical860x672AndScalingHelpers_AreConsistent()
    {
        var summary = new BaseScanSummary(1, 13, 2, 1, 1, 1, 1, 2, 6, 0, 0, 16, new Dictionary<string, int>(), (430f, 336f));
        var attackPlan = new AttackPlan("ne", 0.85f, 0.15f, new Dictionary<string, double> { ["ne"] = 1.0 }, "ne", summary);

        BattlePlan canonical = AttackTask.BuildPlan(attackPlan, fullNoSurrender: true);
        Assert.True(canonical.FullNoSurrender);
        Assert.Equal("ne", canonical.EntryCorner);
        Assert.Equal(2, canonical.Funnel.Count);
        Assert.Equal(5, canonical.Waves.Count);
        Assert.Equal(3, canonical.Spells.Count);
        Assert.All(canonical.Funnel.Concat(canonical.Waves).Concat(canonical.Spells), pt =>
        {
            Assert.InRange(pt.X, 24, AttackTask.ScreenWidth - 1 - 24);
            Assert.InRange(pt.Y, 24, AttackTask.ScreenHeight - 1 - 96);
        });

        // Identity for 860x672 and non-positive dimensions
        Assert.Equal(canonical.Waves[0], AttackTask.ScalePoint(canonical.Waves[0], 860, 672));
        Assert.Equal(canonical.Waves[0], AttackTask.ScalePoint(canonical.Waves[0], 0, 0));
        Assert.Same(canonical, AttackTask.ScalePlan(canonical, 860, 672));

        // 1280x720 scaling matches BuildPlan(plan, w, h, true)
        BattlePlan scaled = AttackTask.BuildPlan(attackPlan, 1280, 720, fullNoSurrender: true);
        BattlePlan scaledExplicit = AttackTask.ScalePlan(canonical, 1280, 720);
        Assert.Equal(scaledExplicit.Funnel, scaled.Funnel);
        Assert.Equal(scaledExplicit.Waves, scaled.Waves);
        Assert.Equal(scaledExplicit.Spells, scaled.Spells);

        var ptSample = canonical.Waves[2];
        var scaledPt = AttackTask.ScalePoint(ptSample, 1280, 720);
        Assert.Equal((int)Math.Round(ptSample.X * (1280.0 / 860.0)), scaledPt.X);
        Assert.Equal((int)Math.Round(ptSample.Y * (720.0 / 672.0)), scaledPt.Y);

        // BuildSideWaves produces corner-local points scaled to target dimensions
        IReadOnlyList<DeployPoint> seWaves = AttackTask.BuildSideWaves("se", 1280, 720);
        Assert.Equal(5, seWaves.Count);
        Assert.All(seWaves, p =>
        {
            Assert.Equal("se", p.Side);
            Assert.True(p.X > 640);
            Assert.True(p.Y > 360);
        });
    }

    // ---------------------------------------------------------------------
    // 6. BattleExecutor.ExecuteBattleAsync (Scaling, Phase 4, Phase 6, Phase 8)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task BattleExecutor_ScalesOnlyOnValidNon860x672PngFrames()
    {
        var tapsCanonical = new List<(int X, int Y)>();
        var cfg = new AttackConfig(
            Sides: ["se"],
            Placement: "single",
            Waves: 1,
            TapsPerBatch: 1,
            HeroAbilities: false,
            UseSiege: false,
            SpeedUp: false);
        var offer = new LootOffer(100_000, 100_000, 1000);

        // Synthetic invalid/empty frame bytes preserve canonical 860x672 coordinates
        await BattleExecutor.ExecuteBattleAsync(
            CreateSession(),
            cfg,
            offer,
            fullNoSurrender: true,
            CancellationToken.None,
            new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>([1, 2, 3]),
                TapAsync: (x, y, _) => { tapsCanonical.Add((x, y)); return Task.CompletedTask; },
                DelayAsync: (_, _) => Task.CompletedTask,
                DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new BattleCardSlot("troop", 110, 622, 1, "goblin")]),
                PollBattleAsync: (_, loot, _) => Task.FromResult(new BattlePollState(true, loot)),
                ClickReturnHomeAsync: _ => Task.FromResult(true),
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero,
                PollInterval: TimeSpan.Zero));

        Assert.All(tapsCanonical, p =>
        {
            Assert.InRange(p.X, 0, 859);
            Assert.InRange(p.Y, 0, 671);
        });

        // Valid 1280x720 PNG frame scales deployment targets beyond 860x672
        byte[] hdFrame = EncodeScreen(1280, 720);
        var tapsHd = new List<(int X, int Y)>();

        await BattleExecutor.ExecuteBattleAsync(
            CreateSession(),
            cfg,
            offer,
            fullNoSurrender: true,
            CancellationToken.None,
            new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>(hdFrame),
                TapAsync: (x, y, _) => { tapsHd.Add((x, y)); return Task.CompletedTask; },
                DelayAsync: (_, _) => Task.CompletedTask,
                DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([new BattleCardSlot("troop", 150, 660, 1, "goblin")]),
                PollBattleAsync: (_, loot, _) => Task.FromResult(new BattlePollState(true, loot)),
                ClickReturnHomeAsync: _ => Task.FromResult(true),
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero,
                PollInterval: TimeSpan.Zero));

        // Deploy taps on "se" at 1280x720 must exceed canonical max X=860
        Assert.Contains(tapsHd, p => p.X > 860);
    }

    [Fact]
    public async Task BattleExecutor_Phase4_DeploysAllCardsOrderedWithSpreadAndMaxBatchCap()
    {
        var taps = new List<(int X, int Y)>();
        var cfg = new AttackConfig(
            Sides: ["nw", "se"],
            Placement: "spread",
            Waves: 3,
            TapsPerBatch: 2,
            MaxBatchesPerCard: 3,
            HeroAbilities: false,
            UseSiege: false,
            SpeedUp: false);

        var archer = new BattleCardSlot("troop", 100, 620, 1, "archer");
        var giant = new BattleCardSlot("troop", 200, 620, 1, "giant");
        var wallBreaker = new BattleCardSlot("troop", 300, 620, 1, "wall_breaker");

        await BattleExecutor.ExecuteBattleAsync(
            CreateSession(),
            cfg,
            new LootOffer(200_000, 200_000, 1000),
            fullNoSurrender: true,
            CancellationToken.None,
            new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>(null),
                TapAsync: (x, y, _) => { taps.Add((x, y)); return Task.CompletedTask; },
                DelayAsync: (_, _) => Task.CompletedTask,
                DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([archer, giant, wallBreaker]),
                PollBattleAsync: (_, loot, _) => Task.FromResult(new BattlePollState(true, loot)),
                ClickReturnHomeAsync: _ => Task.FromResult(true),
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero,
                PollInterval: TimeSpan.Zero));

        // All 3 cards were tapped
        int wbFirstIdx = taps.IndexOf((wallBreaker.X, wallBreaker.Y));
        int giantFirstIdx = taps.IndexOf((giant.X, giant.Y));
        int archerFirstIdx = taps.IndexOf((archer.X, archer.Y));
        Assert.True(wbFirstIdx >= 0 && giantFirstIdx >= 0 && archerFirstIdx >= 0);

        // Phase 3 funnel uses troops[0] (archer) first; in Phase 4, wall_breaker precedes giant precedes archer
        int phase4Start = taps.FindIndex(3, p => p == (wallBreaker.X, wallBreaker.Y));
        int phase4Giant = taps.FindIndex(phase4Start, p => p == (giant.X, giant.Y));
        int phase4Archer = taps.FindIndex(phase4Giant, p => p == (archer.X, archer.Y));
        Assert.True(phase4Start < phase4Giant && phase4Giant < phase4Archer);

        // EffectiveSides=["nw","se"] spread hits both upper-left (nw) and lower-right (se) deploy points
        Assert.Contains(taps, p => p.Y < 300 && p.X < 430);
        Assert.Contains(taps, p => p.Y > 360 && p.X > 430 && p.Y < 580);

        // MaxBatchesPerCard=3 caps card taps across waves=3, tapsPerBatch=2 (2 wave selections max -> 3 deploy taps)
        Assert.Equal(2, taps.Count(p => p == (wallBreaker.X, wallBreaker.Y)));
        Assert.Equal(2, taps.Count(p => p == (giant.X, giant.Y)));
    }

    [Fact]
    public async Task BattleExecutor_Phase6_FiltersSpellsAndTapsSpeed1x()
    {
        string tmplDir = CreateTempDir("coc-p6-tmpl");
        Directory.CreateDirectory(Path.Combine(tmplDir, "buttons"));
        using Mat speed1xTmpl = CreateDistinctPatch(36, 28, seed: 42);
        Cv2.ImWrite(Path.Combine(tmplDir, "buttons", "speed_1x.png"), speed1xTmpl);
        using var templates = new TemplateMatcher(tmplDir);

        byte[] frameWithSpeed1x = EncodeScreen(860, 672, s => Stamp(s, speed1xTmpl, 60, 520));
        int expectedSpeedX = 60 + (speed1xTmpl.Cols / 2);
        int expectedSpeedY = 520 + (speed1xTmpl.Rows / 2);

        var batSpell = new BattleCardSlot("spell", 410, 620, 1, "bat_spell");
        var lightningSpell = new BattleCardSlot("spell", 490, 620, 1, "lightning_spell");
        var eqSpell = new BattleCardSlot("spell", 570, 620, 1, "earthquake_spell");

        var taps = new List<(int X, int Y)>();
        await BattleExecutor.ExecuteBattleAsync(
            CreateSession(),
            new AttackConfig(Spells: "bat", SpeedUp: true, HeroAbilities: false, UseSiege: false),
            new LootOffer(100_000, 100_000, 0),
            fullNoSurrender: true,
            CancellationToken.None,
            new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>(frameWithSpeed1x),
                TapAsync: (x, y, _) => { taps.Add((x, y)); return Task.CompletedTask; },
                DelayAsync: (_, _) => Task.CompletedTask,
                DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([batSpell, lightningSpell, eqSpell]),
                PollBattleAsync: (_, loot, _) => Task.FromResult(new BattlePollState(true, loot)),
                ClickReturnHomeAsync: _ => Task.FromResult(true),
                Templates: templates,
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero,
                PollInterval: TimeSpan.Zero));

        Assert.Contains((batSpell.X, batSpell.Y), taps);
        Assert.DoesNotContain((lightningSpell.X, lightningSpell.Y), taps);
        Assert.DoesNotContain((eqSpell.X, eqSpell.Y), taps);
        Assert.Contains((expectedSpeedX, expectedSpeedY), taps);
    }

    [Fact]
    public async Task BattleExecutor_Phase8And9_PopupSafetyGuardInterceptionAnd4sReturnHomePolling()
    {
        string tmplDir = CreateTempDir("coc-p8-tmpl");
        Directory.CreateDirectory(Path.Combine(tmplDir, "buttons", "okay"));
        Directory.CreateDirectory(Path.Combine(tmplDir, "buttons", "close"));
        Directory.CreateDirectory(Path.Combine(tmplDir, "buttons", "return_home"));

        using Mat exitTitle = CreateDistinctPatch(80, 26, seed: 10);
        using Mat exitCancel = CreateDistinctPatch(64, 28, seed: 20);
        using Mat okayLarge = CreateDistinctPatch(64, 28, seed: 30);
        using Mat returnHome = CreateDistinctPatch(76, 30, seed: 40);

        Cv2.ImWrite(Path.Combine(tmplDir, "buttons", "confirm_exit_title.png"), exitTitle);
        Cv2.ImWrite(Path.Combine(tmplDir, "buttons", "confirm_exit_cancel.png"), exitCancel);
        Cv2.ImWrite(Path.Combine(tmplDir, "buttons", "okay", "large.png"), okayLarge);
        Cv2.ImWrite(Path.Combine(tmplDir, "buttons", "return_home", "return_home.png"), returnHome);
        using var templates = new TemplateMatcher(tmplDir);

        byte[] cleanFrame = EncodeScreen(860, 672);
        byte[] confirmExitFrame = EncodeScreen(860, 672, s =>
        {
            Stamp(s, exitTitle, 380, 240);
            Stamp(s, exitCancel, 280, 420);
            Stamp(s, okayLarge, 520, 420);
        });
        byte[] returnHomeFrame = EncodeScreen(860, 672, s => Stamp(s, returnHome, 390, 540));

        int expectedCancelX = 280 + (exitCancel.Cols / 2);
        int expectedCancelY = 420 + (exitCancel.Rows / 2);
        int expectedOkayX = 520 + (okayLarge.Cols / 2);
        int expectedOkayY = 420 + (okayLarge.Rows / 2);
        int expectedReturnX = 390 + (returnHome.Cols / 2);
        int expectedReturnY = 540 + (returnHome.Rows / 2);

        // Capture sequence:
        // 0: Phase 1 scout (cleanFrame)
        // 1: Phase 8 iter 0 -> Confirm Exit modal (should tap Cancel, delay, continue)
        // 2: Phase 8 iter 1 -> returnHomeFrame (DefaultPollBattleAsync sees return_home -> Ended=true)
        // 3..4: Phase 9 DefaultClickReturnHomeAsync -> 2 blank frames (delays 500ms each), then returnHomeFrame on attempt 3
        byte[][] frames = [cleanFrame, confirmExitFrame, returnHomeFrame, cleanFrame, cleanFrame, returnHomeFrame];
        int frameIdx = 0;

        var taps = new List<(int X, int Y)>();
        var delays = new List<TimeSpan>();
        var clock = new FakeClock(100.0);
        var session = CreateSession(clock);

        var record = await BattleExecutor.ExecuteBattleAsync(
            session,
            new AttackConfig(HeroAbilities: false, UseSiege: false, SpeedUp: false),
            new LootOffer(150_000, 150_000, 500),
            fullNoSurrender: true,
            CancellationToken.None,
            new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult<byte[]?>(frames[Math.Min(frameIdx++, frames.Length - 1)]),
                TapAsync: (x, y, _) => { taps.Add((x, y)); return Task.CompletedTask; },
                DelayAsync: (span, _) => { delays.Add(span); clock.Now += span.TotalSeconds; return Task.CompletedTask; },
                DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([]),
                ClockSeconds: clock.Read,
                Templates: templates,
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero,
                PollInterval: TimeSpan.FromMilliseconds(250)));

        Assert.Contains((expectedCancelX, expectedCancelY), taps);
        Assert.DoesNotContain((expectedOkayX, expectedOkayY), taps);
        Assert.Contains((expectedReturnX, expectedReturnY), taps);
        Assert.DoesNotContain((430, 580), taps);
        Assert.True(delays.Count(d => d == TimeSpan.FromMilliseconds(500)) >= 2);

        var events = session.Rolling.Snapshot();
        Assert.Contains(events, e => e.Kind == "popup_dismissed");
        Assert.Equal("complete", record.Result);
    }

    // ---------------------------------------------------------------------
    // 7. PopupSafetyGuard gem-icon modal guard
    // ---------------------------------------------------------------------

    [Fact]
    public void PopupSafetyGuard_GemIconModal_AlwaysRefusesGenericOkay()
    {
        var okay = new TemplateMatch("buttons/okay/large", 430, 520, 0.99, 100, 40);
        var close = new TemplateMatch("buttons/close/shop", 640, 220, 0.95, 36, 36);

        var withClose = PopupSafetyGuard.EvaluateMatches(
            confirmExitTitle: null,
            confirmExitCancel: null,
            buyDealTitle: null,
            closeButtons: [close],
            okayButton: okay,
            allowGenericOkay: true,
            hasGemIcon: true);

        Assert.Equal(PopupActionKind.Tap, withClose.Kind);
        Assert.Equal("gem_modal", withClose.Modal);
        Assert.Equal(close.X, withClose.X);
        Assert.Equal(close.Y, withClose.Y);

        var withoutClose = PopupSafetyGuard.EvaluateMatches(
            confirmExitTitle: null,
            confirmExitCancel: null,
            buyDealTitle: null,
            closeButtons: [],
            okayButton: okay,
            allowGenericOkay: true,
            hasGemIcon: true);

        Assert.Equal(PopupActionKind.Refuse, withoutClose.Kind);
        Assert.Equal("gem_modal", withoutClose.Modal);
        Assert.False(withoutClose.ShouldTap);

        // Screen-level check with visually orthogonal icons/gem, buttons/okay, and buttons/close
        string tmplDir = CreateTempDir("coc-gem-guard");
        Directory.CreateDirectory(Path.Combine(tmplDir, "icons"));
        Directory.CreateDirectory(Path.Combine(tmplDir, "buttons", "okay"));
        Directory.CreateDirectory(Path.Combine(tmplDir, "buttons", "close"));

        using var gemTmpl = new Mat(24, 24, MatType.CV_8UC3, new Scalar(20, 20, 20));
        Cv2.FillConvexPoly(gemTmpl, [new Point(12, 2), new Point(22, 12), new Point(12, 22), new Point(2, 12)], new Scalar(80, 230, 80));

        using var okayTmpl = new Mat(26, 60, MatType.CV_8UC3, new Scalar(20, 20, 20));
        Cv2.Rectangle(okayTmpl, new Rect(3, 4, 54, 18), new Scalar(40, 200, 40), -1);
        Cv2.Rectangle(okayTmpl, new Rect(14, 9, 32, 8), new Scalar(250, 250, 250), -1);

        using var closeTmpl = new Mat(28, 28, MatType.CV_8UC3, new Scalar(30, 30, 200));
        Cv2.Line(closeTmpl, new Point(5, 5), new Point(22, 22), new Scalar(255, 255, 255), 3);
        Cv2.Line(closeTmpl, new Point(22, 5), new Point(5, 22), new Scalar(255, 255, 255), 3);

        Cv2.ImWrite(Path.Combine(tmplDir, "icons", "gem.png"), gemTmpl);
        Cv2.ImWrite(Path.Combine(tmplDir, "buttons", "okay", "large.png"), okayTmpl);
        Cv2.ImWrite(Path.Combine(tmplDir, "buttons", "close", "shop.png"), closeTmpl);
        using var matcher = new TemplateMatcher(tmplDir);

        using var gemNoCloseScreen = new Mat(672, 860, MatType.CV_8UC3, new Scalar(20, 20, 20));
        Stamp(gemNoCloseScreen, gemTmpl, 400, 320);
        Stamp(gemNoCloseScreen, okayTmpl, 380, 460);
        var screenRefuse = PopupSafetyGuard.EvaluateScreen(matcher, gemNoCloseScreen, allowGenericOkay: true);
        Assert.Equal(PopupActionKind.Refuse, screenRefuse.Kind);
        Assert.Equal("gem_modal", screenRefuse.Modal);

        using var gemWithCloseScreen = gemNoCloseScreen.Clone();
        Stamp(gemWithCloseScreen, closeTmpl, 620, 220);
        var screenClose = PopupSafetyGuard.EvaluateScreen(matcher, gemWithCloseScreen, allowGenericOkay: true);
        Assert.Equal(PopupActionKind.Tap, screenClose.Kind);
        Assert.Equal("gem_modal", screenClose.Modal);
        Assert.Equal(620 + (closeTmpl.Cols / 2), screenClose.X);
        Assert.Equal(220 + (closeTmpl.Rows / 2), screenClose.Y);
    }

    // ---------------------------------------------------------------------
    // 8. LiveTelemetryService.BuildIssues (IsGoblinExtra, EffectiveAlerts, Dragon Duke 28000007)
    // ---------------------------------------------------------------------

    [Fact]
    public void LiveTelemetryService_BuildIssues_HandlesGoblinExtraEffectiveAlertsAndDragonDuke()
    {
        Assert.Equal("Dragon Duke", LiveTelemetryService.ResolveEntityName(28000007, "hero"));
        Assert.True(LiveTelemetryService.IsHeroName("Dragon Duke"));
        Assert.Equal("Duke", LiveTelemetryService.ShortHeroLabel("Dragon Duke"));

        var now = DateTimeOffset.UtcNow;
        var extras = new AccountExtras(
            Alerts:
            [
                new AccountAlert("warn", "Snow: ON in Settings", "Turn Snow OFF in More Settings"),
                new AccountAlert("reward", "Free Shop bundle", "Merry Clashmas FREE bundle"),
                // Should be deduplicated when IsGoblinExtra upgrade is already active
                new AccountAlert("info", "Goblin Worker available", "1-Gem Goblin active"),
            ]);

        var snapshot = new AccountLiveSnapshot(
            FarmNumber: 2,
            LdPlayerIndex: 1,
            AccountName: "Rehaan",
            InstanceDir: "instances/2",
            Serial: "127.0.0.1:5557",
            VmRunning: true,
            VmPid: 1234,
            TopHwnd: 0,
            BindHwnd: 0,
            Resolution: "860×672",
            TownHall: 16,
            PlayerTag: "#ABC12345",
            ExportUtc: now,
            ActiveUpgradesCount: 1,
            Heroes: [new HeroStatusInfo("Dragon Duke", 5, 0)],
            ActiveUpgrades:
            [
                new ActiveUpgradeInfo(
                    DataId: 1000014,
                    Name: "Cannon",
                    Category: "building",
                    CurrentLevel: 20,
                    TargetLevel: 21,
                    TimerSeconds: 3600,
                    ExportUtc: now,
                    EndUtc: now.AddHours(1),
                    IsHelperCooldown: false,
                    IsGoblinExtra: true),
            ],
            UpgradableNames: ["Dragon Duke"],
            UpgradableDate: "2026-12-30",
            TotalAttacks: 10,
            AttacksToday: 2,
            ThreeStarLast20: 8,
            Last20Count: 10,
            AvgDamageLast20: 85.0,
            NegativeAnomalyCount: 0,
            ZeroStarLast10: 0,
            GoldBefore: 1_000_000,
            ElixirBefore: 1_000_000,
            DarkBefore: 50_000,
            TotalGoldGained: 5_000_000,
            TotalElixirGained: 5_000_000,
            TotalDarkGained: 100_000,
            TodayGoldGained: 1_000_000,
            TodayElixirGained: 1_000_000,
            TodayDarkGained: 20_000,
            TotalStars: 25,
            LatestBattle: null,
            RecentBattles: [],
            Extras: extras);

        List<DiagnosticIssueInfo> issues = LiveTelemetryService.BuildIssues([snapshot], checkedVms: true);

        DiagnosticIssueInfo goblinIssue = Assert.Single(issues, i => i.Title.Contains("1-Gem Goblin Worker", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("INFO", goblinIssue.Severity);
        Assert.Contains("zero-gem safety policy", goblinIssue.Detail, StringComparison.OrdinalIgnoreCase);

        DiagnosticIssueInfo snowIssue = Assert.Single(issues, i => i.Title.Contains("Snow: ON", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("WARN", snowIssue.Severity);
        Assert.Contains("More Settings", snowIssue.ActionHint, StringComparison.OrdinalIgnoreCase);

        DiagnosticIssueInfo shopIssue = Assert.Single(issues, i => i.Title.Contains("Free Shop bundle", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("REWARD", shopIssue.Severity);
        Assert.Contains("FREE", shopIssue.ActionHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BattleExecutor_Phase8PopupRefused_SkipsBlindReturnHomeFallback()
    {
        string tmplDir = CreateTempDir("coc-p8-refuse");
        Directory.CreateDirectory(Path.Combine(tmplDir, "buttons", "okay"));

        using Mat exitTitle = CreateDistinctPatch(80, 26, seed: 12);
        using Mat okayLarge = CreateDistinctPatch(64, 28, seed: 34);
        Cv2.ImWrite(Path.Combine(tmplDir, "buttons", "confirm_exit_title.png"), exitTitle);
        Cv2.ImWrite(Path.Combine(tmplDir, "buttons", "okay", "large.png"), okayLarge);
        using var templates = new TemplateMatcher(tmplDir);

        byte[] cleanFrame = EncodeScreen(860, 672);
        byte[] exitNoCancelFrame = EncodeScreen(860, 672, s =>
        {
            Stamp(s, exitTitle, 380, 240);
            Stamp(s, okayLarge, 520, 420);
        });

        int frameIdx = 0;
        byte[]?[] frames = [cleanFrame, exitNoCancelFrame, null];
        var taps = new List<(int X, int Y)>();
        var session = CreateSession();

        var record = await BattleExecutor.ExecuteBattleAsync(
            session,
            new AttackConfig(HeroAbilities: false, UseSiege: false, SpeedUp: false),
            new LootOffer(100_000, 100_000, 0),
            fullNoSurrender: true,
            CancellationToken.None,
            new BattleHooks(
                CaptureFrameAsync: _ => Task.FromResult(frames[Math.Min(frameIdx++, frames.Length - 1)]),
                TapAsync: (x, y, _) => { taps.Add((x, y)); return Task.CompletedTask; },
                DelayAsync: (_, _) => Task.CompletedTask,
                DiscoverCardsAsync: (_, _) => Task.FromResult<IReadOnlyList<BattleCardSlot>>([]),
                Templates: templates,
                ActionDelay: TimeSpan.Zero,
                WaveDelay: TimeSpan.Zero,
                SpellDelay: TimeSpan.Zero,
                PollInterval: TimeSpan.Zero));

        Assert.Equal("popup_refused", record.Result);
        Assert.DoesNotContain((430, 580), taps);
        Assert.DoesNotContain((520 + (okayLarge.Cols / 2), 420 + (okayLarge.Rows / 2)), taps);
        Assert.Contains(session.Rolling.Snapshot(), e => e.Kind == "popup_refused");
    }

    [Fact]
    public void OnnxDetector_DirectMlIoBinding_DoesNotCacheStaleFrameAcrossCalls()
    {
        string? v5Path = FindModelPath("v5_640.onnx");
        if (v5Path is null)
        {
            output.WriteLine("Skipping DirectML stale-frame regression test: v5_640.onnx not present.");
            return;
        }

        string assetsDir = Path.GetDirectoryName(v5Path)!;
        using var detector = OnnxDetector.FromVision52(assetsDir, preferDirectMl: true, resizeMode: OnnxResizeMode.DirectStretch);

        using var blank = new Mat(672, 860, MatType.CV_8UC3, new Scalar(34, 96, 48));
        using var highContrast = new Mat(672, 860, MatType.CV_8UC3, new Scalar(15, 30, 15));
        for (int y = 40; y < 620; y += 90)
        {
            for (int x = 40; x < 800; x += 90)
            {
                Cv2.Rectangle(highContrast, new Rect(x, y, 64, 64), new Scalar(40 + (x % 180), 120 + (y % 120), 230), -1);
                Cv2.Circle(highContrast, new Point(x + 32, y + 32), 20, new Scalar(250, 240, 80), -1);
            }
        }

        IReadOnlyList<Detection> blank1 = detector.Detect(blank, confidenceThreshold: 0.01f, maxDetections: 100);
        IReadOnlyList<Detection> scene = detector.Detect(highContrast, confidenceThreshold: 0.01f, maxDetections: 100);
        IReadOnlyList<Detection> blank2 = detector.Detect(blank, confidenceThreshold: 0.01f, maxDetections: 100);

        float blank1Top = blank1.Count > 0 ? blank1[0].Confidence : 0f;
        float sceneTop = scene.Count > 0 ? scene[0].Confidence : 0f;
        float blank2Top = blank2.Count > 0 ? blank2[0].Confidence : 0f;

        output.WriteLine($"ep={detector.ExecutionProvider} blank1={blank1.Count}(top={blank1Top:F4}) scene={scene.Count}(top={sceneTop:F4}) blank2={blank2.Count}(top={blank2Top:F4})");

        Assert.Equal(blank1.Count, blank2.Count);
        Assert.Equal(blank1Top, blank2Top, precision: 3);
        Assert.True(scene.Count != blank1.Count || MathF.Abs(sceneTop - blank1Top) > 1e-3f,
            "Detector returned identical output for blank and high-contrast frames (stale DirectML IoBinding cache!).");
    }
}
