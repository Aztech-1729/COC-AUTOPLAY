using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace CocAutoplay.Vision;

/// <summary>
/// Input preprocessing &amp; coordinate unscaling mode for <see cref="OnnxDetector"/>.
/// </summary>
public enum OnnxResizeMode
{
    /// <summary>
    /// Aspect-preserving letterbox resize padded with value 114 (legacy default for <see cref="OnnxDetector"/>).
    /// </summary>
    Letterbox = 0,

    /// <summary>
    /// Direct stretch resize to <c>InputWidth x InputHeight</c> without padding, matching Python
    /// <c>vision52.py</c> (<c>cv2.dnn.blobFromImage(image, 1/255.0, (640, 480), swapRB=True)</c>).
    /// </summary>
    DirectStretch = 1,
}

/// <summary>
/// Thread-safe, disposable ONNX Runtime detector wrapper supporting DirectML GPU execution
/// with automatic CPU fallback.
/// </summary>
/// <remarks>
/// Reusable for <c>v5_640.onnx</c>, <c>hall_r6.onnx</c>, <c>detail52.onnx</c>, and <c>coc_cards_v4.onnx</c>.
/// Also exposes pure static helpers (<see cref="LoadClassNames"/>, <see cref="LoadVisionConfig"/>,
/// <see cref="ComputeLetterbox"/>, <see cref="Unletterbox"/>, <see cref="NonMaxSuppression"/>, and
/// <see cref="DecodeYoloOutput"/>) so unit tests run with zero GPU dependency.
/// </remarks>
public sealed class OnnxDetector : IDisposable
{
    public const string CpuProvider = "CPUExecutionProvider";
    public const string DirectMlProvider = "DmlExecutionProvider";
    public const int DefaultInputWidth = 640;
    public const int DefaultInputHeight = 480;
    public const float DefaultLiveThreshold = 0.36f;
    public const float DefaultScoutThreshold = 0.34f;
    public const float DefaultIouThreshold = 0.40f;
    public const byte LetterboxPadValue = 114;

    // Position matches English class names at identical indices in farmbot/assets/vision52.json.
    private static readonly string[] Vision52Labels =
    [
        "eagle",
        "army_camp",
        "heropad",
        "builder_hut",
        "pet_house",
        "bob_hut",
        "archertower",
        "bombtower",
        "heropad",
        "clancastle",
        "collector",
        "dark_storage",
        "cannon",
        "mortar",
        "dark_barracks",
        "dark_spell_factory",
        "elixir_storage",
        "collector",
        "firespitter",
        "gold_storage",
        "collector",
        "hero_hall",
        "helper_hut",
        "inferno",
        "cannon",
        "barracks",
        "scattershot",
        "laboratory",
        "heropad",
        "airsweeper",
        "ad",
        "wizztower",
        "mortar",
        "monolith",
        "multi_archer_tower",
        "multi_gear_tower",
        "heropad",
        "ricochet_cannon",
        "townhall",
        "blacksmith",
        "archertower",
        "hidden_tesla",
        "heropad",
        "workshop",
        "xbow",
        "spell_factory",
        "spell_tower",
        "super_wizard_tower",
        "revenge_tower",
        "giga_bomb",
        "heropad",
        "lava_launcher",
        "air_bombs",
        "roaster",
        "heropad",
        "heropad",
        "heropad",
        "heropad",
        "cake_a_pult",
        "hot_candle",
    ];

    private readonly object _sync = new();
    private readonly string _modelPath;
    private readonly int _directMlDeviceId;
    private readonly int? _intraOpThreads;
    private readonly bool _preferDirectMl;
    private static readonly float[] ByteToUnitFloat = BuildByteLut();
    private readonly string _outputName;
    private readonly int[] _concreteOutputDims;
    private InferenceSession _session;
    private readonly RunOptions _runOptions;
    private string _executionProvider;
    private bool _disposed;
    // Reusable scratch buffers eliminate ALL per-frame heap/LOH GC allocations (~1.2 MB -> ~0 KB) in Detect().
    private byte[]? _bgrScratch;
    private float[]? _tensorScratch;
    private float[]? _outputScratch;
    private OrtValue? _inputOrtValue;
    private OrtValue? _outputOrtValue;
    private OrtIoBinding? _ioBinding;
    private float[]? _bestScoresScratch;
    private int[]? _bestClassesScratch;
    private readonly List<Detection> _candidateScratch = new(64);
    private Mat? _resizedScratch;
    private Mat? _paddedScratch;
    private Mat? _convertScratch;
    private bool _ioBindingDisabled;

    private static float[] BuildByteLut()
    {
        float[] lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            lut[i] = i / 255f;
        }
        return lut;
    }

    public string ModelPath => _modelPath;
    public string InputName { get; }
    public int InputWidth { get; }
    public int InputHeight { get; }
    public OnnxResizeMode ResizeMode { get; }
    public IReadOnlyList<string> ClassNames { get; }
    public float DefaultConfidenceThreshold { get; }
    public string ExecutionProvider
    {
        get
        {
            lock (_sync)
            {
                return _executionProvider;
            }
        }
    }

    public bool UsingDirectML => string.Equals(ExecutionProvider, DirectMlProvider, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Creates an ONNX session for any local model file, attempting DirectML first (when preferred)
    /// and falling back safely to CPU if DirectML is unavailable or fails initialization.
    /// Defaults to <see cref="OnnxResizeMode.Letterbox"/> for backward compatibility.
    /// </summary>
    public OnnxDetector(
        string modelPath,
        IReadOnlyList<string>? classNames = null,
        string? configJsonPath = null,
        bool preferDirectMl = true,
        int directMlDeviceId = 0,
        int? intraOpThreads = null,
        bool verifySha256 = false,
        OnnxResizeMode resizeMode = OnnxResizeMode.Letterbox)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentOutOfRangeException.ThrowIfNegative(directMlDeviceId);
        if (intraOpThreads.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(intraOpThreads.Value, 1);
        }

        string fullPath = Path.GetFullPath(modelPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"ONNX model file not found: {fullPath}", fullPath);
        }

        VisionConfig? config = null;
        if (!string.IsNullOrWhiteSpace(configJsonPath))
        {
            config = LoadVisionConfig(configJsonPath);
            if (verifySha256)
            {
                string fileName = Path.GetFileName(fullPath);
                if (config.ExpectedSha256.TryGetValue(fileName, out string? expectedHash) &&
                    !VerifyFileSha256(fullPath, expectedHash))
                {
                    throw new InvalidDataException($"SHA-256 checksum mismatch for model '{fileName}'.");
                }
            }
        }

        _modelPath = fullPath;
        _preferDirectMl = preferDirectMl;
        _directMlDeviceId = directMlDeviceId;
        _intraOpThreads = intraOpThreads;
        ResizeMode = resizeMode;
        ClassNames = classNames ?? config?.Classes ?? [];
        DefaultConfidenceThreshold = config?.LiveThreshold ?? DefaultLiveThreshold;

        (_session, _executionProvider) = CreateSession(fullPath, preferDirectMl, directMlDeviceId, intraOpThreads);
        _runOptions = new RunOptions();

        InputName = _session.InputMetadata.Keys.FirstOrDefault()
            ?? throw new InvalidDataException($"Model '{Path.GetFileName(fullPath)}' exposes no inputs.");
        _outputName = _session.OutputMetadata.Keys.FirstOrDefault()
            ?? throw new InvalidDataException($"Model '{Path.GetFileName(fullPath)}' exposes no outputs.");

        int[] dims = _session.InputMetadata[InputName].Dimensions;
        if (dims.Length == 4 && dims[2] > 0 && dims[3] > 0)
        {
            InputHeight = dims[2];
            InputWidth = dims[3];
        }
        else
        {
            InputHeight = DefaultInputHeight;
            InputWidth = DefaultInputWidth;
        }

        _concreteOutputDims = _session.OutputMetadata[_outputName].Dimensions;
    }

    /// <summary>
    /// Convenience factory for loading bundled <c>v5_640.onnx</c> together with <c>vision52.json</c>.
    /// Defaults to <see cref="OnnxResizeMode.DirectStretch"/> matching Python <c>vision52.py</c>.
    /// </summary>
    public static OnnxDetector FromVision52(
        string assetsDirectory,
        bool preferDirectMl = true,
        bool verifySha256 = false,
        OnnxResizeMode resizeMode = OnnxResizeMode.DirectStretch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetsDirectory);
        string modelPath = Path.Combine(assetsDirectory, "v5_640.onnx");
        string configPath = Path.Combine(assetsDirectory, "vision52.json");
        return new OnnxDetector(
            modelPath,
            classNames: null,
            configJsonPath: configPath,
            preferDirectMl: preferDirectMl,
            verifySha256: verifySha256,
            resizeMode: resizeMode);
    }

    /// <summary>
    /// Loads class names from a <c>vision52.json</c>-style configuration file.
    /// </summary>
    public static IReadOnlyList<string> LoadClassNames(string jsonPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
        string fullPath = Path.GetFullPath(jsonPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Vision config file not found: {fullPath}", fullPath);
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(fullPath));
        return ParseClasses(doc.RootElement);
    }

    /// <summary>
    /// Parses the full typed <see cref="VisionConfig"/> from <c>vision52.json</c>.
    /// </summary>
    public static VisionConfig LoadVisionConfig(string jsonPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
        string fullPath = Path.GetFullPath(jsonPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Vision config file not found: {fullPath}", fullPath);
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(fullPath));
        JsonElement root = doc.RootElement;
        IReadOnlyList<string> classes = ParseClasses(root);

        float live = root.TryGetProperty("live", out JsonElement liveEl) && liveEl.TryGetSingle(out float lVal)
            ? lVal
            : DefaultLiveThreshold;
        float scout = root.TryGetProperty("scout", out JsonElement scoutEl) && scoutEl.TryGetSingle(out float sVal)
            ? sVal
            : DefaultScoutThreshold;

        List<string> detailLabels = [];
        float detailThreshold = 0.75f;
        if (root.TryGetProperty("details", out JsonElement detailsEl) && detailsEl.ValueKind == JsonValueKind.Object)
        {
            if (detailsEl.TryGetProperty("labels", out JsonElement labelsEl) && labelsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in labelsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } label)
                    {
                        detailLabels.Add(label);
                    }
                }
            }

            if (detailsEl.TryGetProperty("threshold", out JsonElement threshEl) && threshEl.TryGetSingle(out float tVal))
            {
                detailThreshold = tVal;
            }
        }

        Dictionary<string, string> hashes = new(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("sha256", out JsonElement shaEl) && shaEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in shaEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } hex)
                {
                    hashes[prop.Name] = hex;
                }
            }
        }

        return new VisionConfig(classes, live, scout, detailLabels, detailThreshold, hashes);
    }

    /// <summary>
    /// Verifies a local file's SHA-256 hex digest using a constant-time comparison.
    /// </summary>
    public static bool VerifyFileSha256(string filePath, string expectedHex)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(expectedHex))
        {
            return false;
        }

        byte[] expectedBytes;
        try
        {
            expectedBytes = Convert.FromHexString(expectedHex.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        using FileStream stream = File.OpenRead(filePath);
        byte[] actualBytes = SHA256.HashData(stream);
        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    /// <summary>
    /// Maps a <c>vision52.json</c> class index/name to the canonical tactical label used by <c>vision52.py</c>.
    /// </summary>
    public static string MapClassNameToLabel(int classId, string className)
    {
        if (classId >= 0 && classId < Vision52Labels.Length &&
            string.Equals(className, GetExpectedVision52Name(classId), StringComparison.OrdinalIgnoreCase))
        {
            return Vision52Labels[classId];
        }

        return NormalizeFallbackLabel(className);
    }

    /// <summary>
    /// Computes aspect-preserving letterbox parameters mapping source dimensions into model input dimensions.
    /// </summary>
    public static LetterboxInfo ComputeLetterbox(int sourceWidth, int sourceHeight, int inputWidth, int inputHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceHeight, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputHeight, 1);

        float scale = MathF.Min((float)inputWidth / sourceWidth, (float)inputHeight / sourceHeight);
        int resizedW = Math.Clamp((int)MathF.Round(sourceWidth * scale), 1, inputWidth);
        int resizedH = Math.Clamp((int)MathF.Round(sourceHeight * scale), 1, inputHeight);
        float padX = (inputWidth - resizedW) * 0.5f;
        float padY = (inputHeight - resizedH) * 0.5f;

        return new LetterboxInfo(inputWidth, inputHeight, sourceWidth, sourceHeight, scale, padX, padY);
    }

    /// <summary>
    /// Maps a bounding box from letterboxed model coordinates back to clamped source pixel coordinates.
    /// </summary>
    public static BoundingBox Unletterbox(BoundingBox modelBox, LetterboxInfo info)
    {
        float x1 = (modelBox.X1 - info.PadX) / info.Scale;
        float y1 = (modelBox.Y1 - info.PadY) / info.Scale;
        float x2 = (modelBox.X2 - info.PadX) / info.Scale;
        float y2 = (modelBox.Y2 - info.PadY) / info.Scale;
        return new BoundingBox(x1, y1, x2, y2).Clamp(info.SourceWidth, info.SourceHeight);
    }

    /// <summary>
    /// Maps a bounding box from direct-stretch model coordinates back to clamped source pixel coordinates
    /// (<c>x * sourceWidth / inputWidth</c>, <c>y * sourceHeight / inputHeight</c>), matching Python <c>vision52.py</c>.
    /// </summary>
    public static BoundingBox UnscaleDirectStretch(
        BoundingBox modelBox,
        int inputWidth,
        int inputHeight,
        int sourceWidth,
        int sourceHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputHeight, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceHeight, 1);

        float scaleX = (float)sourceWidth / inputWidth;
        float scaleY = (float)sourceHeight / inputHeight;
        return new BoundingBox(
            modelBox.X1 * scaleX,
            modelBox.Y1 * scaleY,
            modelBox.X2 * scaleX,
            modelBox.Y2 * scaleY).Clamp(sourceWidth, sourceHeight);
    }

    /// <summary>
    /// Direct-stretch resizes a BGR <see cref="Mat"/> to <c>(inputWidth, inputHeight)</c> without padding
    /// into a normalized RGB NCHW <c>float[]</c> tensor buffer, matching <c>cv2.dnn.blobFromImage(1/255.0, swapRB=True)</c>.
    /// </summary>
    public static float[] PreprocessDirectStretch(Mat bgrFrame, int inputWidth, int inputHeight)
    {
        ArgumentNullException.ThrowIfNull(bgrFrame);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputHeight, 1);
        if (bgrFrame.Empty())
        {
            throw new ArgumentException("Input frame is empty.", nameof(bgrFrame));
        }

        using var resized = new Mat();
        Cv2.Resize(bgrFrame, resized, new Size(inputWidth, inputHeight), 0, 0, InterpolationFlags.Linear);

        int planeSize = inputWidth * inputHeight;
        int byteCount = planeSize * 3;
        byte[] rawBgr = new byte[byteCount];
        float[] tensor = new float[byteCount];

        if (resized.Channels() == 3)
        {
            FillTensorFromBgrLut(resized, rawBgr, tensor, planeSize);
        }
        else if (resized.Channels() == 4)
        {
            using var bgr = new Mat();
            Cv2.CvtColor(resized, bgr, ColorConversionCodes.BGRA2BGR);
            FillTensorFromBgrLut(bgr, rawBgr, tensor, planeSize);
        }
        else
        {
            using var bgr = new Mat();
            Cv2.CvtColor(resized, bgr, ColorConversionCodes.GRAY2BGR);
            FillTensorFromBgrLut(bgr, rawBgr, tensor, planeSize);
        }

        return tensor;
    }

    /// <summary>
    /// Letterboxes a BGR <see cref="Mat"/> into a normalized RGB NCHW <c>float[]</c> tensor buffer.
    /// </summary>
    public static float[] PreprocessLetterbox(
        Mat bgrFrame,
        int inputWidth,
        int inputHeight,
        out LetterboxInfo info)
    {
        ArgumentNullException.ThrowIfNull(bgrFrame);
        if (bgrFrame.Empty())
        {
            throw new ArgumentException("Input frame is empty.", nameof(bgrFrame));
        }

        info = ComputeLetterbox(bgrFrame.Cols, bgrFrame.Rows, inputWidth, inputHeight);
        int resizedW = Math.Clamp((int)MathF.Round(bgrFrame.Cols * info.Scale), 1, inputWidth);
        int resizedH = Math.Clamp((int)MathF.Round(bgrFrame.Rows * info.Scale), 1, inputHeight);
        int padLeft = (inputWidth - resizedW) / 2;
        int padRight = inputWidth - resizedW - padLeft;
        int padTop = (inputHeight - resizedH) / 2;
        int padBottom = inputHeight - resizedH - padTop;

        info = info with { PadX = padLeft, PadY = padTop };

        using var resized = new Mat();
        Cv2.Resize(bgrFrame, resized, new Size(resizedW, resizedH), 0, 0, InterpolationFlags.Linear);

        using var padded = new Mat();
        Cv2.CopyMakeBorder(
            resized,
            padded,
            padTop,
            padBottom,
            padLeft,
            padRight,
            BorderTypes.Constant,
            new Scalar(LetterboxPadValue, LetterboxPadValue, LetterboxPadValue));

        using var rgb = new Mat();
        if (padded.Channels() == 3)
        {
            Cv2.CvtColor(padded, rgb, ColorConversionCodes.BGR2RGB);
        }
        else if (padded.Channels() == 4)
        {
            Cv2.CvtColor(padded, rgb, ColorConversionCodes.BGRA2RGB);
        }
        else
        {
            Cv2.CvtColor(padded, rgb, ColorConversionCodes.GRAY2RGB);
        }

        int planeSize = inputWidth * inputHeight;
        int byteCount = planeSize * 3;
        byte[] rawRgb = new byte[byteCount];
        float[] tensor = new float[byteCount];
        if (rgb.IsContinuous())
        {
            Marshal.Copy(rgb.Data, rawRgb, 0, byteCount);
        }
        else
        {
            using Mat contiguous = rgb.Clone();
            Marshal.Copy(contiguous.Data, rawRgb, 0, byteCount);
        }

        float[] lut = ByteToUnitFloat;
        for (int i = 0; i < planeSize; i++)
        {
            int src = i * 3;
            tensor[i] = lut[rawRgb[src]];
            tensor[planeSize + i] = lut[rawRgb[src + 1]];
            tensor[(2 * planeSize) + i] = lut[rawRgb[src + 2]];
        }
        return tensor;
    }

    private static void FillTensorFromBgrLut(Mat bgrOrOther, byte[] rawBgr, float[] tensor, int planeSize)
    {
        int byteCount = planeSize * 3;
        if (bgrOrOther.IsContinuous())
        {
            Marshal.Copy(bgrOrOther.Data, rawBgr, 0, byteCount);
        }
        else
        {
            using Mat contiguous = bgrOrOther.Clone();
            Marshal.Copy(contiguous.Data, rawBgr, 0, byteCount);
        }

        float[] lut = ByteToUnitFloat;
        int gOff = planeSize;
        int bOff = planeSize * 2;
        int src = 0;
        for (int i = 0; i < planeSize; i++, src += 3)
        {
            // Direct BGR -> planar RGB using 256-entry L1 float LUT (skips OpenCV CvtColor pass completely).
            tensor[i] = lut[rawBgr[src + 2]];
            tensor[gOff + i] = lut[rawBgr[src + 1]];
            tensor[bOff + i] = lut[rawBgr[src]];
        }
    }

    private float[] PreprocessLetterboxPooled(Mat bgrFrame, out LetterboxInfo info)
    {
        ArgumentNullException.ThrowIfNull(bgrFrame);
        if (bgrFrame.Empty())
        {
            throw new ArgumentException("Input frame is empty.", nameof(bgrFrame));
        }

        info = ComputeLetterbox(bgrFrame.Cols, bgrFrame.Rows, InputWidth, InputHeight);
        int resizedW = Math.Clamp((int)MathF.Round(bgrFrame.Cols * info.Scale), 1, InputWidth);
        int resizedH = Math.Clamp((int)MathF.Round(bgrFrame.Rows * info.Scale), 1, InputHeight);
        int padLeft = (InputWidth - resizedW) / 2;
        int padRight = InputWidth - resizedW - padLeft;
        int padTop = (InputHeight - resizedH) / 2;
        int padBottom = InputHeight - resizedH - padTop;
        info = info with { PadX = padLeft, PadY = padTop };

        _resizedScratch ??= new Mat();
        _paddedScratch ??= new Mat();
        Cv2.Resize(bgrFrame, _resizedScratch, new Size(resizedW, resizedH), 0, 0, InterpolationFlags.Linear);
        Cv2.CopyMakeBorder(
            _resizedScratch,
            _paddedScratch,
            padTop,
            padBottom,
            padLeft,
            padRight,
            BorderTypes.Constant,
            new Scalar(LetterboxPadValue, LetterboxPadValue, LetterboxPadValue));

        int planeSize = InputWidth * InputHeight;
        int byteCount = planeSize * 3;
        if (_bgrScratch is null || _bgrScratch.Length != byteCount)
            _bgrScratch = new byte[byteCount];
        if (_tensorScratch is null || _tensorScratch.Length != byteCount)
            _tensorScratch = new float[byteCount];

        if (_paddedScratch.Channels() == 3)
        {
            FillTensorFromBgrLut(_paddedScratch, _bgrScratch, _tensorScratch, planeSize);
        }
        else if (_paddedScratch.Channels() == 4)
        {
            _convertScratch ??= new Mat();
            Cv2.CvtColor(_paddedScratch, _convertScratch, ColorConversionCodes.BGRA2BGR);
            FillTensorFromBgrLut(_convertScratch, _bgrScratch, _tensorScratch, planeSize);
        }
        else
        {
            _convertScratch ??= new Mat();
            Cv2.CvtColor(_paddedScratch, _convertScratch, ColorConversionCodes.GRAY2BGR);
            FillTensorFromBgrLut(_convertScratch, _bgrScratch, _tensorScratch, planeSize);
        }

        return _tensorScratch;
    }

    private float[] PreprocessDirectStretchPooled(Mat bgrFrame)
    {
        ArgumentNullException.ThrowIfNull(bgrFrame);
        if (bgrFrame.Empty())
        {
            throw new ArgumentException("Input frame is empty.", nameof(bgrFrame));
        }

        _resizedScratch ??= new Mat();
        Cv2.Resize(bgrFrame, _resizedScratch, new Size(InputWidth, InputHeight), 0, 0, InterpolationFlags.Linear);

        int planeSize = InputWidth * InputHeight;
        int byteCount = planeSize * 3;
        if (_bgrScratch is null || _bgrScratch.Length != byteCount)
            _bgrScratch = new byte[byteCount];
        if (_tensorScratch is null || _tensorScratch.Length != byteCount)
            _tensorScratch = new float[byteCount];

        if (_resizedScratch.Channels() == 3)
        {
            FillTensorFromBgrLut(_resizedScratch, _bgrScratch, _tensorScratch, planeSize);
        }
        else if (_resizedScratch.Channels() == 4)
        {
            _convertScratch ??= new Mat();
            Cv2.CvtColor(_resizedScratch, _convertScratch, ColorConversionCodes.BGRA2BGR);
            FillTensorFromBgrLut(_convertScratch, _bgrScratch, _tensorScratch, planeSize);
        }
        else
        {
            _convertScratch ??= new Mat();
            Cv2.CvtColor(_resizedScratch, _convertScratch, ColorConversionCodes.GRAY2BGR);
            FillTensorFromBgrLut(_convertScratch, _bgrScratch, _tensorScratch, planeSize);
        }

        return _tensorScratch;
    }

    /// <summary>
    /// Applies greedy Non-Maximum Suppression sorted descending by confidence.
    /// </summary>
    /// <remarks>
    /// Per-class suppression is used by default (<paramref name="classAgnostic"/> = <c>false</c>);
    /// pass <c>true</c> for cross-class suppression matching <c>cv2.dnn.NMSBoxes</c> in <c>vision52_decode.py</c>.
    /// </remarks>
    public static IReadOnlyList<Detection> NonMaxSuppression(
        IReadOnlyList<Detection> candidates,
        float iouThreshold = DefaultIouThreshold,
        float confidenceThreshold = 0f,
        int maxDetections = 300,
        bool classAgnostic = false)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentOutOfRangeException.ThrowIfLessThan(iouThreshold, 0f);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iouThreshold, 1f);
        ArgumentOutOfRangeException.ThrowIfNegative(maxDetections);

        if (candidates.Count == 0 || maxDetections == 0)
        {
            return [];
        }

        List<Detection> ordered = candidates
            .Where(d => float.IsFinite(d.Confidence) && d.Confidence >= confidenceThreshold && d.Box.IsValid)
            .OrderByDescending(d => d.Confidence)
            .ThenBy(d => d.ClassId)
            .ThenBy(d => d.Box.X1)
            .ThenBy(d => d.Box.Y1)
            .ToList();

        List<Detection> kept = new(Math.Min(ordered.Count, maxDetections));
        for (int i = 0; i < ordered.Count && kept.Count < maxDetections; i++)
        {
            Detection current = ordered[i];
            bool suppressed = false;

            for (int j = 0; j < kept.Count; j++)
            {
                Detection existing = kept[j];
                if (!classAgnostic && existing.ClassId != current.ClassId)
                {
                    continue;
                }

                if (existing.Box.IoU(current.Box) > iouThreshold)
                {
                    suppressed = true;
                    break;
                }
            }

            if (!suppressed)
            {
                kept.Add(current);
            }
        }

        return kept;
    }

    /// <summary>
    /// Decodes a YOLO CHW prediction tensor <c>[4 + numClasses, anchors]</c> (e.g., <c>[64, 4800]</c>)
    /// into NMS-filtered <see cref="Detection"/> instances.
    /// </summary>
    public static IReadOnlyList<Detection> DecodeYoloOutput(
        ReadOnlySpan<float> output,
        int channels,
        int anchors,
        IReadOnlyList<string> classNames,
        float confidenceThreshold,
        float iouThreshold = DefaultIouThreshold,
        LetterboxInfo? letterbox = null,
        int maxDetections = 300,
        bool classAgnostic = false)
    {
        ArgumentNullException.ThrowIfNull(classNames);
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 5);
        ArgumentOutOfRangeException.ThrowIfNegative(anchors);

        int required = checked(channels * anchors);
        if (output.Length < required)
        {
            throw new ArgumentException($"Output buffer length {output.Length} is smaller than {channels}x{anchors}={required}.", nameof(output));
        }

        int numClasses = channels - 4;
        List<Detection> candidates = [];

        for (int a = 0; a < anchors; a++)
        {
            float bestScore = -1f;
            int bestClass = -1;

            for (int c = 0; c < numClasses; c++)
            {
                float score = output[((4 + c) * anchors) + a];
                if (float.IsFinite(score) && score > bestScore)
                {
                    bestScore = score;
                    bestClass = c;
                }
            }

            if (bestClass < 0 || bestScore < confidenceThreshold)
            {
                continue;
            }

            float cx = output[a];
            float cy = output[anchors + a];
            float w = output[(2 * anchors) + a];
            float h = output[(3 * anchors) + a];
            if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(w) || !float.IsFinite(h) || w <= 0f || h <= 0f)
            {
                continue;
            }

            BoundingBox box = BoundingBox.FromCenterSize(cx, cy, w, h);
            if (letterbox is not null)
            {
                box = Unletterbox(box, letterbox);
            }

            if (!box.IsValid)
            {
                continue;
            }

            string className = bestClass < classNames.Count ? classNames[bestClass] : $"class_{bestClass}";
            string label = MapClassNameToLabel(bestClass, className);
            candidates.Add(new Detection(bestClass, className, label, bestScore, box));
        }

        return NonMaxSuppression(candidates, iouThreshold, confidenceThreshold, maxDetections, classAgnostic);
    }

    /// <summary>
    /// Decodes a YOLO CHW prediction tensor <c>[4 + numClasses, anchors]</c> using direct-stretch coordinate unscaling.
    /// </summary>
    public static IReadOnlyList<Detection> DecodeYoloOutputDirectStretch(
        ReadOnlySpan<float> output,
        int channels,
        int anchors,
        IReadOnlyList<string> classNames,
        float confidenceThreshold,
        int inputWidth,
        int inputHeight,
        int sourceWidth,
        int sourceHeight,
        float iouThreshold = DefaultIouThreshold,
        int maxDetections = 300,
        bool classAgnostic = false)
    {
        ArgumentNullException.ThrowIfNull(classNames);
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 5);
        ArgumentOutOfRangeException.ThrowIfNegative(anchors);

        int required = checked(channels * anchors);
        if (output.Length < required)
        {
            throw new ArgumentException($"Output buffer length {output.Length} is smaller than {channels}x{anchors}={required}.", nameof(output));
        }

        int numClasses = channels - 4;
        List<Detection> candidates = [];

        for (int a = 0; a < anchors; a++)
        {
            float bestScore = -1f;
            int bestClass = -1;

            for (int c = 0; c < numClasses; c++)
            {
                float score = output[((4 + c) * anchors) + a];
                if (float.IsFinite(score) && score > bestScore)
                {
                    bestScore = score;
                    bestClass = c;
                }
            }

            if (bestClass < 0 || bestScore < confidenceThreshold)
            {
                continue;
            }

            float cx = output[a];
            float cy = output[anchors + a];
            float w = output[(2 * anchors) + a];
            float h = output[(3 * anchors) + a];
            if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(w) || !float.IsFinite(h) || w <= 0f || h <= 0f)
            {
                continue;
            }

            BoundingBox box = UnscaleDirectStretch(
                BoundingBox.FromCenterSize(cx, cy, w, h),
                inputWidth,
                inputHeight,
                sourceWidth,
                sourceHeight);
            if (!box.IsValid)
            {
                continue;
            }

            string className = bestClass < classNames.Count ? classNames[bestClass] : $"class_{bestClass}";
            string label = MapClassNameToLabel(bestClass, className);
            candidates.Add(new Detection(bestClass, className, label, bestScore, box));
        }

        return NonMaxSuppression(candidates, iouThreshold, confidenceThreshold, maxDetections, classAgnostic);
    }

    /// <summary>
    /// Runs a raw tensor forward pass (useful for <c>detail52.onnx</c>, <c>hall_r6.onnx</c>, and <c>coc_cards_v4.onnx</c>).
    /// Automatically retries on CPU if DirectML fails at runtime.
    /// </summary>
    public (float[] Data, int[] Dimensions) RunRaw(float[] inputData, int[] inputDimensions)
    {
        ArgumentNullException.ThrowIfNull(inputData);
        ArgumentNullException.ThrowIfNull(inputDimensions);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var tensor = new DenseTensor<float>(inputData, inputDimensions);
            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor(InputName, tensor),
            };

            IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results;
            try
            {
                results = _session.Run(inputs);
            }
            catch (Exception) when (string.Equals(_executionProvider, DirectMlProvider, StringComparison.OrdinalIgnoreCase))
            {
                // Construct replacement CPU session BEFORE disposing the old DirectML session
                // so a failed CPU fallback never leaves _session disposed.
                (InferenceSession cpuSession, string cpuProvider) = CreateSession(
                    _modelPath,
                    preferDirectMl: false,
                    _directMlDeviceId,
                    _intraOpThreads);
                InferenceSession oldSession = _session;
                DisposeBindingUnlocked();
                _session = cpuSession;
                _executionProvider = cpuProvider;
                _ioBindingDisabled = false;
                try
                {
                    oldSession.Dispose();
                }
                catch
                {
                    // Best-effort cleanup of the failed DirectML session.
                }

                results = _session.Run(inputs);
            }

            using (results)
            {
                Tensor<float> output = results[0].AsTensor<float>();
                int[] dims = output.Dimensions.ToArray();
                float[] data = output.ToArray();
                return (data, dims);
            }
        }
    }

    /// <summary>
    /// Runs configured preprocessing (<see cref="OnnxResizeMode.Letterbox"/> or <see cref="OnnxResizeMode.DirectStretch"/>),
    /// zero-allocation OrtValue/IoBinding inference, and cache-friendly sequential class-major YOLO decoding + NMS
    /// on a BGR OpenCV frame.
    /// </summary>
    public IReadOnlyList<Detection> Detect(
        Mat bgrFrame,
        float? confidenceThreshold = null,
        float iouThreshold = DefaultIouThreshold,
        int maxDetections = 300,
        bool classAgnostic = true)
    {
        ArgumentNullException.ThrowIfNull(bgrFrame);
        float cutoff = confidenceThreshold ?? DefaultConfidenceThreshold;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int sourceWidth = bgrFrame.Cols;
            int sourceHeight = bgrFrame.Rows;
            LetterboxInfo? letterbox = null;
            float[] input = ResizeMode == OnnxResizeMode.DirectStretch
                ? PreprocessDirectStretchPooled(bgrFrame)
                : PreprocessLetterboxPooled(bgrFrame, out letterbox);

            if (TryRunBoundUnlocked(input, out ReadOnlySpan<float> boundOut, out int[] boundDims))
            {
                if (boundDims.Length != 3 || boundDims[0] != 1)
                {
                    throw new InvalidDataException($"Unexpected detector output shape: [{string.Join(", ", boundDims)}]. Expected [1, C, N].");
                }
                return DecodeYoloOutputPooled(boundOut, boundDims[1], boundDims[2], cutoff, iouThreshold, letterbox, sourceWidth, sourceHeight, maxDetections, classAgnostic);
            }

            (float[] data, int[] dims) = RunRaw(input, [1, 3, InputHeight, InputWidth]);
            if (dims.Length != 3 || dims[0] != 1)
            {
                throw new InvalidDataException($"Unexpected detector output shape: [{string.Join(", ", dims)}]. Expected [1, C, N].");
            }
            return DecodeYoloOutputPooled(data, dims[1], dims[2], cutoff, iouThreshold, letterbox, sourceWidth, sourceHeight, maxDetections, classAgnostic);
        }
    }

    private bool TryRunBoundUnlocked(float[] input, out ReadOnlySpan<float> outputSpan, out int[] outputDims)
    {
        outputSpan = default;
        outputDims = [];

        if (_ioBindingDisabled || _concreteOutputDims.Length != 3 || _concreteOutputDims[0] != 1 || _concreteOutputDims[1] <= 0 || _concreteOutputDims[2] <= 0)
        {
            return false;
        }

        int outLength = checked(_concreteOutputDims[0] * _concreteOutputDims[1] * _concreteOutputDims[2]);
        if (_ioBinding is null || _inputOrtValue is null || _outputOrtValue is null || _outputScratch is null || _outputScratch.Length != outLength)
        {
            DisposeBindingUnlocked();
            try
            {
                _outputScratch = new float[outLength];
                long[] inShape = [1, 3, InputHeight, InputWidth];
                long[] outShape = [_concreteOutputDims[0], _concreteOutputDims[1], _concreteOutputDims[2]];
                _inputOrtValue = OrtValue.CreateTensorValueFromMemory(input, inShape);
                _outputOrtValue = OrtValue.CreateTensorValueFromMemory(_outputScratch, outShape);
                _ioBinding = _session.CreateIoBinding();
                _ioBinding.BindInput(InputName, _inputOrtValue);
                _ioBinding.BindOutput(_outputName, _outputOrtValue);
            }
            catch
            {
                DisposeBindingUnlocked();
                _ioBindingDisabled = true;
                return false;
            }
        }

        try
        {
            // DirectML caches CPU->GPU uploads inside OrtIoBinding unless BindInput is refreshed
            // before RunWithBinding; re-binding the reused OrtValue prevents stale-frame detections.
            _ioBinding.BindInput(InputName, _inputOrtValue);
            _session.RunWithBinding(_runOptions, _ioBinding);
        }
        catch (Exception) when (string.Equals(_executionProvider, DirectMlProvider, StringComparison.OrdinalIgnoreCase))
        {
            DisposeBindingUnlocked();
            // Fall back safely to CPU session via RunRaw path on next call.
            _ioBindingDisabled = true;
            return false;
        }
        catch
        {
            DisposeBindingUnlocked();
            _ioBindingDisabled = true;
            return false;
        }

        outputSpan = _outputScratch;
        outputDims = _concreteOutputDims;
        return true;
    }

    private IReadOnlyList<Detection> DecodeYoloOutputPooled(
        ReadOnlySpan<float> output,
        int channels,
        int anchors,
        float confidenceThreshold,
        float iouThreshold,
        LetterboxInfo? letterbox,
        int sourceWidth,
        int sourceHeight,
        int maxDetections,
        bool classAgnostic)
    {
        if (channels < 5 || anchors <= 0)
        {
            return [];
        }

        int numClasses = channels - 4;
        if (_bestScoresScratch is null || _bestScoresScratch.Length < anchors)
            _bestScoresScratch = new float[anchors];
        if (_bestClassesScratch is null || _bestClassesScratch.Length < anchors)
            _bestClassesScratch = new int[anchors];

        Span<float> bestScores = _bestScoresScratch.AsSpan(0, anchors);
        Span<int> bestClasses = _bestClassesScratch.AsSpan(0, anchors);
        bestScores.Fill(-1f);
        bestClasses.Fill(-1);

        // Class-major sequential scan: 100% L1-cache-friendly contiguous reads instead of 19.2 KB strided jumps.
        for (int c = 0; c < numClasses; c++)
        {
            int rowOffset = (4 + c) * anchors;
            ReadOnlySpan<float> row = output.Slice(rowOffset, anchors);
            for (int a = 0; a < anchors; a++)
            {
                float score = row[a];
                if (score > bestScores[a] && !float.IsPositiveInfinity(score))
                {
                    bestScores[a] = score;
                    bestClasses[a] = c;
                }
            }
        }

        _candidateScratch.Clear();
        for (int a = 0; a < anchors; a++)
        {
            float score = bestScores[a];
            int bestClass = bestClasses[a];
            if (bestClass < 0 || score < confidenceThreshold)
            {
                continue;
            }

            float cx = output[a];
            float cy = output[anchors + a];
            float w = output[(2 * anchors) + a];
            float h = output[(3 * anchors) + a];
            if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(w) || !float.IsFinite(h) || w <= 0f || h <= 0f)
            {
                continue;
            }

            BoundingBox rawBox = BoundingBox.FromCenterSize(cx, cy, w, h);
            BoundingBox box = letterbox is not null
                ? Unletterbox(rawBox, letterbox)
                : UnscaleDirectStretch(rawBox, InputWidth, InputHeight, sourceWidth, sourceHeight);
            if (!box.IsValid)
            {
                continue;
            }

            string className = bestClass < ClassNames.Count ? ClassNames[bestClass] : $"class_{bestClass}";
            string label = MapClassNameToLabel(bestClass, className);
            _candidateScratch.Add(new Detection(bestClass, className, label, score, box));
        }

        return _candidateScratch.Count == 0
            ? []
            : NonMaxSuppression(_candidateScratch, iouThreshold, confidenceThreshold, maxDetections, classAgnostic);
    }

    private void DisposeBindingUnlocked()
    {
        _ioBinding?.Dispose();
        _outputOrtValue?.Dispose();
        _inputOrtValue?.Dispose();
        _ioBinding = null;
        _outputOrtValue = null;
        _inputOrtValue = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeBindingUnlocked();
            _runOptions.Dispose();
            _resizedScratch?.Dispose();
            _paddedScratch?.Dispose();
            _convertScratch?.Dispose();
            _resizedScratch = null;
            _paddedScratch = null;
            _convertScratch = null;
            _bgrScratch = null;
            _tensorScratch = null;
            _outputScratch = null;
            _bestScoresScratch = null;
            _bestClassesScratch = null;
            _candidateScratch.Clear();
            _session.Dispose();
        }
    }

    private static (InferenceSession Session, string Provider) CreateSession(
        string modelPath,
        bool preferDirectMl,
        int directMlDeviceId,
        int? intraOpThreads)
    {
        if (preferDirectMl)
        {
            SessionOptions? dmlOptions = null;
            try
            {
                dmlOptions = BuildBaseOptions(intraOpThreads);
                dmlOptions.EnableMemoryPattern = false;
                dmlOptions.AppendExecutionProvider_DML(directMlDeviceId);
                var session = new InferenceSession(modelPath, dmlOptions);
                dmlOptions.Dispose();
                return (session, DirectMlProvider);
            }
            catch
            {
                dmlOptions?.Dispose();
                // DirectML unavailable on this host/GPU; fall through to CPU session.
            }
        }

        using SessionOptions cpuOptions = BuildBaseOptions(intraOpThreads);
        return (new InferenceSession(modelPath, cpuOptions), CpuProvider);
    }

    private static SessionOptions BuildBaseOptions(int? intraOpThreads)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = intraOpThreads ?? Math.Clamp(Environment.ProcessorCount, 1, 4),
        };
        return options;
    }

    private static IReadOnlyList<string> ParseClasses(JsonElement root)
    {
        if (!root.TryGetProperty("classes", out JsonElement classesEl) || classesEl.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Vision config JSON is missing a valid 'classes' array.");
        }

        List<string> names = [];
        foreach (JsonElement item in classesEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new InvalidDataException("Vision config 'classes' array contains an invalid or empty entry.");
            }

            names.Add(item.GetString()!);
        }

        if (names.Count == 0)
        {
            throw new InvalidDataException("Vision config 'classes' array is empty.");
        }

        return names;
    }

    private static string? GetExpectedVision52Name(int classId) => classId switch
    {
        0 => "Eagle Artillery",
        1 => "Army Camp",
        2 => "Barbarian King Banner",
        3 => "Builder's Hut",
        4 => "Pet House",
        5 => "B.O.B.'s Hut",
        6 => "Archer Tower",
        7 => "Bomb Tower",
        8 => "Royal Champion Banner",
        9 => "Clan Castle",
        10 => "Dark Elixir Drill",
        11 => "Dark Elixir Storage",
        12 => "Double Cannon",
        13 => "Multi Mortar",
        14 => "Dark Barracks",
        15 => "Dark Spell Factory",
        16 => "Elixir Storage",
        17 => "Elixir Collector",
        18 => "Firespitter",
        19 => "Gold Storage",
        20 => "Gold Mine",
        21 => "Hero Hall",
        22 => "Helper Hut",
        23 => "Inferno Tower",
        24 => "Cannon",
        25 => "Barracks",
        26 => "Scattershot",
        27 => "Laboratory",
        28 => "Minion Prince Banner",
        29 => "Air Sweeper",
        30 => "Air Defense",
        31 => "Wizard Tower",
        32 => "Mortar",
        33 => "Monolith",
        34 => "Multi-Archer Tower",
        35 => "Multi-Gear Tower",
        36 => "Archer Queen Banner",
        37 => "Ricochet Cannon",
        38 => "Town Hall",
        39 => "Blacksmith",
        40 => "Archer Tower (Fast Attack)",
        41 => "Hidden Tesla",
        42 => "Grand Warden Banner",
        43 => "Workshop",
        44 => "X-Bow",
        45 => "Spell Factory",
        46 => "Spell Tower",
        47 => "Super Wizard Tower",
        48 => "Revenge Tower",
        49 => "Giga Bomb",
        50 => "Dragon Duke Banner",
        51 => "Lava Launcher",
        52 => "Air Bombs",
        53 => "Roaster",
        54 => "Barbarian King Altar",
        55 => "Archer Queen Altar",
        56 => "Grand Warden Altar",
        57 => "Royal Champion Altar",
        58 => "Cake-a-Pult",
        59 => "Hot Candle",
        _ => null,
    };

    private static string NormalizeFallbackLabel(string className) =>
        className.Trim().ToLowerInvariant() switch
        {
            "town hall" or "townhall" or "th13" => "townhall",
            "air defense" or "ad" => "ad",
            "air sweeper" or "airsweeper" => "airsweeper",
            "inferno tower" or "inferno" => "inferno",
            "eagle artillery" or "eagle" => "eagle",
            "scattershot" => "scattershot",
            "x-bow" or "xbow" => "xbow",
            "gold mine" or "elixir collector" or "dark elixir drill" or "collector" => "collector",
            "monolith" => "monolith",
            "firespitter" => "firespitter",
            "spell tower" or "spell_tower" => "spell_tower",
            var other => other.Replace(' ', '_').Replace('-', '_'),
        };
}
