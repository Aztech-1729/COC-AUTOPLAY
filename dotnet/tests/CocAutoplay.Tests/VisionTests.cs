using CocAutoplay.Vision;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class VisionTests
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

    private static string RequireVision52JsonPath()
    {
        string root = FindRepoRoot()
            ?? throw new InvalidOperationException("Could not locate farmbot/assets/vision52.json from test output directory.");
        return Path.Combine(root, "farmbot", "assets", "vision52.json");
    }

    [Fact]
    public void FrameDiff_IdenticalFrames_ReturnsZero()
    {
        byte[] frame = [10, 20, 30, 40, 50, 60, 70, 80, 90];
        Assert.Equal(0.0, FrameDiff.ComputeChangeRatio(frame, frame, channels: 3, threshold: 25));
        Assert.Equal(0.0, FrameDiff.ComputeChangeRatio(frame, frame, channels: 1, threshold: 1));
    }

    [Fact]
    public void FrameDiff_EmptyFrames_ReturnsZero()
    {
        Assert.Equal(0.0, FrameDiff.ComputeChangeRatio([], [], channels: 3, threshold: 25));
    }

    [Fact]
    public void FrameDiff_LengthOrChannelMismatch_ReturnsOne()
    {
        byte[] a = [1, 2, 3, 4, 5, 6];
        byte[] b = [1, 2, 3];
        Assert.Equal(1.0, FrameDiff.ComputeChangeRatio(a, b, channels: 3, threshold: 25));

        byte[] misaligned = [1, 2, 3, 4, 5];
        Assert.Equal(1.0, FrameDiff.ComputeChangeRatio(misaligned, misaligned, channels: 3, threshold: 25));
    }

    [Fact]
    public void FrameDiff_EqualLuminanceHueSwap_RegistersAsChanged()
    {
        // Equal channel-sum hue swaps (luminance close or identical) must register when per-channel diff >= 25.
        byte[] before = [120, 80, 100, 120, 80, 100];
        byte[] after = [80, 100, 100, 80, 100, 100];
        byte[] redDominant = [200, 100, 100];
        byte[] blueDominant = [100, 100, 200];

        Assert.Equal(1.0, FrameDiff.ComputeChangeRatio(before, after, channels: 3, threshold: 25));
        Assert.Equal(1.0, FrameDiff.ComputeChangeRatio(redDominant, blueDominant, channels: 3, threshold: 25));
    }

    [Fact]
    public void FrameDiff_ThresholdBoundaryAndPartialChange_AreExact()
    {
        // 4 pixels (3 channels each):
        // p0: diff 24 (below threshold 25 -> unchanged)
        // p1: diff 25 (equal to threshold 25 -> changed)
        // p2: diff 0  (unchanged)
        // p3: diff 50 on B channel (changed)
        byte[] before =
        [
            100, 100, 100,
            100, 100, 100,
            10,  20,  30,
            50,  50,  50,
        ];
        byte[] after =
        [
            124, 100, 100,
            125, 100, 100,
            10,  20,  30,
            50,  50,  100,
        ];

        Assert.Equal(0.5, FrameDiff.ComputeChangeRatio(before, after, channels: 3, threshold: 25), precision: 6);
    }

    [Fact]
    public void FrameDiff_InvalidArguments_Throw()
    {
        byte[] sample = [1, 2, 3];
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameDiff.ComputeChangeRatio(sample, sample, channels: 0, threshold: 25));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameDiff.ComputeChangeRatio(sample, sample, channels: 3, threshold: -1));
    }

    [Fact]
    public void LoadClassNames_RealVision52Json_ParsesAll60Classes()
    {
        string jsonPath = RequireVision52JsonPath();
        IReadOnlyList<string> classes = OnnxDetector.LoadClassNames(jsonPath);

        Assert.Equal(60, classes.Count);
        Assert.Equal("Eagle Artillery", classes[0]);
        Assert.Equal("Air Sweeper", classes[29]);
        Assert.Equal("Air Defense", classes[30]);
        Assert.Equal("Town Hall", classes[38]);
        Assert.Equal("Hot Candle", classes[59]);

        Assert.Equal("eagle", OnnxDetector.MapClassNameToLabel(0, classes[0]));
        Assert.Equal("airsweeper", OnnxDetector.MapClassNameToLabel(29, classes[29]));
        Assert.Equal("ad", OnnxDetector.MapClassNameToLabel(30, classes[30]));
        Assert.Equal("townhall", OnnxDetector.MapClassNameToLabel(38, classes[38]));
    }

    [Fact]
    public void LoadVisionConfig_RealVision52Json_ParsesThresholdsAndHashes()
    {
        string jsonPath = RequireVision52JsonPath();
        VisionConfig config = OnnxDetector.LoadVisionConfig(jsonPath);

        Assert.Equal(60, config.Classes.Count);
        Assert.Equal(0.36f, config.LiveThreshold, precision: 3);
        Assert.Equal(0.34f, config.ScoutThreshold, precision: 3);
        Assert.Equal(36, config.DetailLabels.Count);
        Assert.Equal(0.75f, config.DetailThreshold, precision: 3);
        Assert.True(config.ExpectedSha256.ContainsKey("v5_640.onnx"));
        Assert.True(config.ExpectedSha256.ContainsKey("detail52.onnx"));
    }

    [Fact]
    public void LoadClassNames_MissingFile_Throws()
    {
        Assert.Throws<FileNotFoundException>(() =>
            OnnxDetector.LoadClassNames(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json")));
    }

    [Fact]
    public void LoadClassNames_InvalidJson_Throws()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"bad-vision-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(temp, """{"classes": []}""");
            Assert.Throws<InvalidDataException>(() => OnnxDetector.LoadClassNames(temp));
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    [Fact]
    public void Letterbox_RoundTrip_MapsBackToSourceCoordinates()
    {
        LetterboxInfo info = OnnxDetector.ComputeLetterbox(1280, 720, 640, 480);
        Assert.Equal(0.5f, info.Scale, precision: 4);
        Assert.Equal(0f, info.PadX, precision: 4);
        Assert.Equal(60f, info.PadY, precision: 4);

        // Source box (200, 100, 400, 300) -> model (100, 110, 200, 210)
        var modelBox = new BoundingBox(100f, 110f, 200f, 210f);
        BoundingBox restored = OnnxDetector.Unletterbox(modelBox, info);

        Assert.Equal(200f, restored.X1, precision: 2);
        Assert.Equal(100f, restored.Y1, precision: 2);
        Assert.Equal(400f, restored.X2, precision: 2);
        Assert.Equal(300f, restored.Y2, precision: 2);
    }

    [Fact]
    public void NonMaxSuppression_PerClassAndClassAgnostic_WorkAsExpected()
    {
        var highAd = new Detection(30, "Air Defense", "ad", 0.90f, new BoundingBox(100, 100, 160, 160));
        var dupAd = new Detection(30, "Air Defense", "ad", 0.75f, new BoundingBox(105, 105, 165, 165));
        var farAd = new Detection(30, "Air Defense", "ad", 0.70f, new BoundingBox(300, 300, 360, 360));
        var overlapInferno = new Detection(23, "Inferno Tower", "inferno", 0.65f, new BoundingBox(102, 102, 162, 162));
        var lowScore = new Detection(30, "Air Defense", "ad", 0.15f, new BoundingBox(500, 500, 550, 550));

        Detection[] candidates = [dupAd, lowScore, farAd, highAd, overlapInferno];

        IReadOnlyList<Detection> perClass = OnnxDetector.NonMaxSuppression(candidates, iouThreshold: 0.40f, confidenceThreshold: 0.30f, classAgnostic: false);
        Assert.Equal(3, perClass.Count);
        Assert.Equal(0.90f, perClass[0].Confidence);
        Assert.Equal(farAd, perClass[1]);
        Assert.Equal(overlapInferno, perClass[2]);

        IReadOnlyList<Detection> agnostic = OnnxDetector.NonMaxSuppression(candidates, iouThreshold: 0.40f, confidenceThreshold: 0.30f, classAgnostic: true);
        Assert.Equal(2, agnostic.Count);
        Assert.Equal(highAd, agnostic[0]);
        Assert.Equal(farAd, agnostic[1]);

        IReadOnlyList<Detection> capped = OnnxDetector.NonMaxSuppression(candidates, iouThreshold: 0.40f, confidenceThreshold: 0.30f, maxDetections: 1);
        Assert.Single(capped);
        Assert.Equal(highAd, capped[0]);
    }

    [Fact]
    public void DecodeYoloOutput_DecodesPlantedDetectionsAndSuppressesDuplicate()
    {
        const int channels = 64;
        const int anchors = 8;
        float[] output = new float[channels * anchors];
        string[] classNames = Enumerable.Range(0, 60).Select(i => i == 38 ? "Town Hall" : i == 30 ? "Air Defense" : $"cls_{i}").ToArray();

        static void Plant(float[] buf, int anchorCount, int idx, float cx, float cy, float w, float h, int classId, float score)
        {
            buf[idx] = cx;
            buf[anchorCount + idx] = cy;
            buf[(2 * anchorCount) + idx] = w;
            buf[(3 * anchorCount) + idx] = h;
            buf[((4 + classId) * anchorCount) + idx] = score;
        }

        // Town Hall + overlapping weaker Town Hall + Air Defense elsewhere.
        Plant(output, anchors, 0, 320f, 240f, 60f, 60f, 38, 0.91f);
        Plant(output, anchors, 1, 322f, 242f, 58f, 58f, 38, 0.65f);
        Plant(output, anchors, 2, 120f, 100f, 40f, 40f, 30, 0.80f);

        IReadOnlyList<Detection> dets = OnnxDetector.DecodeYoloOutput(
            output,
            channels,
            anchors,
            classNames,
            confidenceThreshold: 0.36f,
            iouThreshold: 0.40f);

        Assert.Equal(2, dets.Count);
        Assert.Equal("townhall", dets[0].Label);
        Assert.Equal("ad", dets[1].Label);
        Assert.Equal(0.91f, dets[0].Confidence, precision: 3);
    }

    [Fact]
    public void BasePlanner_SummarizeAndPlanAttack_AvoidsHeavyCoreAndSweepers()
    {
        Detection[] detections =
        [
            new(38, "Town Hall", "townhall", 0.95f, BoundingBox.FromCenterSize(220, 150, 70, 70), Level: 15),
            new(0, "Eagle Artillery", "eagle", 0.90f, BoundingBox.FromCenterSize(180, 140, 60, 60)),
            new(23, "Inferno Tower", "inferno", 0.88f, BoundingBox.FromCenterSize(240, 190, 45, 45)),
            new(26, "Scattershot", "scattershot", 0.85f, BoundingBox.FromCenterSize(200, 120, 50, 50)),
            new(30, "Air Defense", "ad", 0.92f, BoundingBox.FromCenterSize(160, 180, 40, 40)),
            new(30, "Air Defense", "ad", 0.87f, BoundingBox.FromCenterSize(260, 140, 40, 40)),
            new(29, "Air Sweeper", "airsweeper", 0.82f, BoundingBox.FromCenterSize(210, 160, 35, 35)),
            new(44, "X-Bow", "xbow", 0.80f, BoundingBox.FromCenterSize(230, 170, 40, 40)),
            new(20, "Gold Mine", "collector", 0.78f, BoundingBox.FromCenterSize(900, 600, 35, 35)),
            new(17, "Elixir Collector", "collector", 0.76f, BoundingBox.FromCenterSize(950, 560, 35, 35)),
        ];

        AttackPlan plan = BasePlanner.PlanAttack(detections, imageWidth: 1280, imageHeight: 720);

        Assert.Equal(1, plan.Summary.TownHallCount);
        Assert.Equal(15, plan.Summary.TownHallLevel);
        Assert.Equal(2, plan.Summary.AirDefenseCount);
        Assert.Equal(1, plan.Summary.AirSweeperCount);
        Assert.Equal(1, plan.Summary.InfernoCount);
        Assert.Equal(1, plan.Summary.EagleCount);
        Assert.Equal(1, plan.Summary.ScattershotCount);
        Assert.Equal(1, plan.Summary.XBowCount);
        Assert.Equal(2, plan.Summary.CollectorCount);
        Assert.Equal(10, plan.Summary.TotalDetections);

        Assert.Equal("se", plan.EntryCorner);
        Assert.True(plan.CornerThreatScores["nw"] > plan.CornerThreatScores["se"]);
    }

    [Fact]
    public void BasePlanner_SweeperArc_PenalizesTargetedCorner()
    {
        // Symmetric empty defense list with one center sweeper pointing toward NW (-135 degrees).
        var arcs = new[] { new SweeperArc(CenterX: 640f, CenterY: 360f, FacingAngleDegrees: -135f, HalfAngleDegrees: 50f) };

        AttackPlan plan = BasePlanner.PlanAttack([], imageWidth: 1280, imageHeight: 720, sweeperArcs: arcs);

        Assert.True(plan.CornerThreatScores["nw"] > plan.CornerThreatScores["se"]);
        Assert.NotEqual("nw", plan.EntryCorner);
    }

    [Fact]
    public void BasePlanner_EmptyDetections_IsDeterministic()
    {
        AttackPlan plan = BasePlanner.PlanAttack([], imageWidth: 1280, imageHeight: 720);
        Assert.Equal("nw", plan.EntryCorner);
        Assert.Equal(0, plan.Summary.TotalDetections);
        Assert.All(plan.CornerThreatScores.Values, score => Assert.Equal(0.0, score));
        Assert.Throws<ArgumentOutOfRangeException>(() => BasePlanner.PlanAttack([], 0, 720));
    }

    [Fact]
    public async Task WinRtOcrAdapter_HandlesStubAndEmptyInputCleanly()
    {
        IOcrEngine ocr = new WinRtOcrAdapter();
        OcrResult empty = await ocr.RecognizeAsync(ReadOnlyMemory<byte>.Empty);
        Assert.False(empty.Success);
        Assert.NotEmpty(empty.EngineName);

        if (!ocr.IsAvailable)
        {
            OcrResult stub = await ocr.RecognizeAsync(new byte[] { 1, 2, 3, 4 });
            Assert.False(stub.Success);
            Assert.Contains("net10.0-windows10.0.19041.0", stub.ErrorMessage);
        }
    }

    [Fact]
    public void OnnxDetector_Vision52ModelSmokeTest_LoadsAndRunsIfPresent()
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
            // Native runtime or DirectML GPU unavailable on this runner; skip cleanly.
            return;
        }

        using (detector)
        {
            Assert.Equal(60, detector.ClassNames.Count);
            Assert.Equal(640, detector.InputWidth);
            Assert.Equal(480, detector.InputHeight);
            Assert.True(
                detector.ExecutionProvider == OnnxDetector.DirectMlProvider ||
                detector.ExecutionProvider == OnnxDetector.CpuProvider);

            float[] blank = new float[1 * 3 * 480 * 640];
            (float[] data, int[] dims) = detector.RunRaw(blank, [1, 3, 480, 640]);
            Assert.Equal([1, 64, 4800], dims);
            Assert.Equal(64 * 4800, data.Length);
        }
    }
}
