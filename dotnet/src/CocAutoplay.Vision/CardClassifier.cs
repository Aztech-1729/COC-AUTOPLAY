using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace CocAutoplay.Vision;

/// <summary>
/// Confident classification result produced by <see cref="CardClassifier"/>.
/// </summary>
public sealed record CardClassification(
    string Label,
    float Score,
    float SecondScore,
    float Margin,
    int ClassIndex);

/// <summary>
/// Thread-safe, disposable ONNX Runtime classifier for <c>coc_cards_v4.onnx</c>,
/// matching Python <c>farmbot/card_vision.py</c> preprocessing and decision thresholds.
/// </summary>
public sealed class CardClassifier : IDisposable
{
    public const string DefaultFilename = "coc_cards_v4.onnx";
    public const int PatchWidth = 12;
    public const int PatchHeight = 10;
    public const int Channels = 3;
    public const int PixelCount = PatchWidth * PatchHeight;
    public const int FeatureCount = PixelCount * Channels; // 360
    public const float DefaultMinScore = 0.65f;
    public const float DefaultMinMargin = 0.40f;
    public const float MinStd = 8.0f;

    // Matches farmbot/armybar.py ART = (0.28, 0.80, 0.14, 0.88)
    private const double ArtTopRatio = 0.28;
    private const double ArtBottomRatio = 0.80;
    private const double ArtLeftRatio = 0.14;
    private const double ArtRightRatio = 0.88;

    private readonly object _sync = new();
    private readonly InferenceSession _session;
    private readonly RunOptions _runOptions;
    private readonly float[] _featureScratch = new float[FeatureCount];
    private readonly byte[] _byteScratch = new byte[FeatureCount];
    private readonly float[] _outputScratch;
    private OrtValue? _inputOrtValue;
    private OrtValue? _outputOrtValue;
    private OrtIoBinding? _ioBinding;
    private Mat? _resizedScratch;
    private Mat? _convertScratch;
    private bool _ioBindingDisabled;
    private bool _disposed;

    public string ModelPath { get; }
    public IReadOnlyList<string> Labels { get; }
    public string InputName { get; }
    public string OutputName { get; }

    public CardClassifier(string modelPath, int? intraOpThreads = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (intraOpThreads.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(intraOpThreads.Value, 1);
        }

        string fullPath = Path.GetFullPath(modelPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Card classifier model not found: {fullPath}", fullPath);
        }

        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = intraOpThreads ?? 1,
        };

        var session = new InferenceSession(fullPath, options);
        try
        {
            IReadOnlyList<string> labels = ReadLabelsFromMetadata(session, fullPath);

            string inputName = session.InputMetadata.Keys.FirstOrDefault()
                ?? throw new InvalidDataException($"Card classifier '{Path.GetFileName(fullPath)}' exposes no inputs.");
            string outputName = session.OutputMetadata.Keys.FirstOrDefault()
                ?? throw new InvalidDataException($"Card classifier '{Path.GetFileName(fullPath)}' exposes no outputs.");

            int[] inDims = session.InputMetadata[inputName].Dimensions;
            if (inDims.Length != 2 || (inDims[0] > 0 && inDims[0] != 1) || inDims[1] != FeatureCount)
            {
                throw new InvalidDataException(
                    $"Unexpected card classifier input shape [{string.Join(", ", inDims)}]; expected [1, {FeatureCount}].");
            }

            int[] outDims = session.OutputMetadata[outputName].Dimensions;
            if (outDims.Length != 2 || (outDims[0] > 0 && outDims[0] != 1) || outDims[1] != labels.Count)
            {
                throw new InvalidDataException(
                    $"Unexpected card classifier output shape [{string.Join(", ", outDims)}]; expected [1, {labels.Count}].");
            }

            ModelPath = fullPath;
            Labels = labels;
            InputName = inputName;
            OutputName = outputName;
            _session = session;
            _runOptions = new RunOptions();
            _outputScratch = new float[labels.Count];
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Loads <c>coc_cards_v4.onnx</c> from an assets directory (e.g. <c>farmbot/assets</c>).
    /// </summary>
    public static CardClassifier FromAssetsDirectory(string assetsDirectory, int? intraOpThreads = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetsDirectory);
        return new CardClassifier(Path.Combine(assetsDirectory, DefaultFilename), intraOpThreads);
    }

    /// <summary>
    /// Attempts to load a <see cref="CardClassifier"/> from <paramref name="modelPath"/> without throwing
    /// if the file is missing or invalid.
    /// </summary>
    public static bool TryLoad(string? modelPath, out CardClassifier? classifier)
    {
        classifier = null;
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            return false;
        }

        try
        {
            classifier = new CardClassifier(modelPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Computes the card portrait art ROI (<c>ART = (0.28, 0.80, 0.14, 0.88)</c>) within a card slot
    /// clamped safely inside <c>[0, screenWidth) x [0, screenHeight)</c>.
    /// </summary>
    public static Rect ComputeCardArtRect(
        int slotLeft,
        int slotTop,
        int slotWidth,
        int slotHeight,
        int screenWidth,
        int screenHeight,
        int pad = 0)
    {
        if (slotWidth <= 0 || slotHeight <= 0 || screenWidth <= 0 || screenHeight <= 0)
        {
            return new Rect(0, 0, 0, 0);
        }

        int x0 = Math.Clamp(slotLeft + (int)(slotWidth * ArtLeftRatio) - pad, 0, screenWidth);
        int x1 = Math.Clamp(slotLeft + (int)(slotWidth * ArtRightRatio) + pad, 0, screenWidth);
        int y0 = Math.Clamp(slotTop + (int)(slotHeight * ArtTopRatio) - pad, 0, screenHeight);
        int y1 = Math.Clamp(slotTop + (int)(slotHeight * ArtBottomRatio) + pad, 0, screenHeight);

        return x1 > x0 && y1 > y0 ? new Rect(x0, y0, x1 - x0, y1 - y0) : new Rect(0, 0, 0, 0);
    }

    /// <summary>
    /// Extracts the normalized 360-element BGR feature vector matching <c>farmbot/card_vision.py</c>:
    /// BGR <c>12x10</c> <c>INTER_AREA</c> resize, per-channel mean subtraction, divided by <c>max(std, 8.0)</c>.
    /// </summary>
    public static float[] ExtractFeatures(Mat bgrPatch)
    {
        float[] features = new float[FeatureCount];
        ExtractFeatures(bgrPatch, features);
        return features;
    }

    /// <summary>
    /// Writes the normalized 360-element BGR feature vector into <paramref name="destination"/>.
    /// </summary>
    public static void ExtractFeatures(Mat bgrPatch, Span<float> destination)
    {
        ArgumentNullException.ThrowIfNull(bgrPatch);
        if (bgrPatch.Empty())
        {
            throw new ArgumentException("Input card patch is empty.", nameof(bgrPatch));
        }

        if (destination.Length < FeatureCount)
        {
            throw new ArgumentException($"Destination span must have length >= {FeatureCount}.", nameof(destination));
        }

        using var resized = new Mat();
        using var converted = new Mat();
        byte[] rawBytes = new byte[FeatureCount];
        ExtractFeaturesCore(bgrPatch, resized, converted, rawBytes, destination);
    }

    /// <summary>
    /// Evaluates raw class logits against <paramref name="labels"/> using <c>winner &gt;= minScore</c>
    /// and <c>winner - second &gt;= minMargin</c>, rejecting any non-finite logit arrays.
    /// </summary>
    public static CardClassification? EvaluateLogits(
        ReadOnlySpan<float> logits,
        IReadOnlyList<string> labels,
        float minScore = DefaultMinScore,
        float minMargin = DefaultMinMargin)
    {
        ArgumentNullException.ThrowIfNull(labels);
        if (labels.Count < 2 || logits.Length != labels.Count)
        {
            return null;
        }

        int bestIdx = -1;
        float bestScore = float.NegativeInfinity;
        float secondScore = float.NegativeInfinity;

        for (int i = 0; i < logits.Length; i++)
        {
            float score = logits[i];
            if (!float.IsFinite(score))
            {
                return null;
            }

            if (score > bestScore)
            {
                secondScore = bestScore;
                bestScore = score;
                bestIdx = i;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }

        if (bestIdx < 0)
        {
            return null;
        }

        float margin = bestScore - secondScore;
        if (bestScore < minScore || margin < minMargin)
        {
            return null;
        }

        return new CardClassification(labels[bestIdx], bestScore, secondScore, margin, bestIdx);
    }

    /// <summary>
    /// Runs inference on a BGR card art patch and returns the raw output scores vector.
    /// </summary>
    public float[] RunLogits(Mat bgrPatch)
    {
        ArgumentNullException.ThrowIfNull(bgrPatch);
        if (bgrPatch.Empty())
        {
            throw new ArgumentException("Input card patch is empty.", nameof(bgrPatch));
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ReadOnlySpan<float> logits = RunUnlocked(bgrPatch);
            return logits.ToArray();
        }
    }

    /// <summary>
    /// Classifies a BGR card art patch, returning <c>null</c> when confidence or margin thresholds fail.
    /// </summary>
    public CardClassification? Classify(
        Mat bgrPatch,
        float minScore = DefaultMinScore,
        float minMargin = DefaultMinMargin)
    {
        ArgumentNullException.ThrowIfNull(bgrPatch);
        if (bgrPatch.Empty())
        {
            return null;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ReadOnlySpan<float> logits = RunUnlocked(bgrPatch);
            return EvaluateLogits(logits, Labels, minScore, minMargin);
        }
    }

    /// <summary>
    /// Crops the portrait art region (<see cref="ComputeCardArtRect"/>) from <paramref name="screen"/>
    /// and classifies the slot.
    /// </summary>
    public CardClassification? ClassifyCardSlot(
        Mat screen,
        int slotLeft,
        int slotTop,
        int slotWidth,
        int slotHeight,
        float minScore = DefaultMinScore,
        float minMargin = DefaultMinMargin)
    {
        if (screen is null || screen.Empty())
        {
            return null;
        }

        Rect artRect = ComputeCardArtRect(slotLeft, slotTop, slotWidth, slotHeight, screen.Cols, screen.Rows);
        if (artRect.Width <= 0 || artRect.Height <= 0)
        {
            return null;
        }

        using var patch = new Mat(screen, artRect);
        return Classify(patch, minScore, minMargin);
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="bgrPatch"/> classifies confidently as <paramref name="expectedLabel"/>.
    /// </summary>
    public bool Corroborates(
        Mat bgrPatch,
        string expectedLabel,
        float minScore = DefaultMinScore,
        float minMargin = DefaultMinMargin)
    {
        if (string.IsNullOrWhiteSpace(expectedLabel) || bgrPatch is null || bgrPatch.Empty())
        {
            return false;
        }

        CardClassification? result = Classify(bgrPatch, minScore, minMargin);
        return result is not null && string.Equals(result.Label, expectedLabel.Trim(), StringComparison.OrdinalIgnoreCase);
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
            _convertScratch?.Dispose();
            _resizedScratch = null;
            _convertScratch = null;
            _session.Dispose();
        }
    }

    private ReadOnlySpan<float> RunUnlocked(Mat bgrPatch)
    {
        _resizedScratch ??= new Mat();
        _convertScratch ??= new Mat();
        ExtractFeaturesCore(bgrPatch, _resizedScratch, _convertScratch, _byteScratch, _featureScratch);

        if (TryRunBoundUnlocked(out ReadOnlySpan<float> boundOut))
        {
            return boundOut;
        }

        var tensor = new DenseTensor<float>(_featureScratch, [1, FeatureCount]);
        var inputs = new List<NamedOnnxValue>(1)
        {
            NamedOnnxValue.CreateFromTensor(InputName, tensor),
        };

        using var results = _session.Run(inputs);
        Tensor<float> output = results[0].AsTensor<float>();
        int count = Math.Min(Labels.Count, (int)output.Length);
        for (int i = 0; i < count; i++)
        {
            _outputScratch[i] = output.GetValue(i);
        }

        return _outputScratch.AsSpan(0, count);
    }

    private bool TryRunBoundUnlocked(out ReadOnlySpan<float> outputSpan)
    {
        outputSpan = default;
        if (_ioBindingDisabled)
        {
            return false;
        }

        if (_ioBinding is null || _inputOrtValue is null || _outputOrtValue is null)
        {
            DisposeBindingUnlocked();
            try
            {
                long[] inShape = [1, FeatureCount];
                long[] outShape = [1, Labels.Count];
                _inputOrtValue = OrtValue.CreateTensorValueFromMemory(_featureScratch, inShape);
                _outputOrtValue = OrtValue.CreateTensorValueFromMemory(_outputScratch, outShape);
                _ioBinding = _session.CreateIoBinding();
                _ioBinding.BindInput(InputName, _inputOrtValue);
                _ioBinding.BindOutput(OutputName, _outputOrtValue);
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
            _session.RunWithBinding(_runOptions, _ioBinding);
        }
        catch
        {
            DisposeBindingUnlocked();
            _ioBindingDisabled = true;
            return false;
        }

        outputSpan = _outputScratch;
        return true;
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

    private static void ExtractFeaturesCore(
        Mat sourcePatch,
        Mat resizedScratch,
        Mat convertScratch,
        byte[] rawBytesScratch,
        Span<float> destination)
    {
        Mat bgrSource = sourcePatch;
        int channels = sourcePatch.Channels();
        if (channels == 4)
        {
            Cv2.CvtColor(sourcePatch, convertScratch, ColorConversionCodes.BGRA2BGR);
            bgrSource = convertScratch;
        }
        else if (channels == 1)
        {
            Cv2.CvtColor(sourcePatch, convertScratch, ColorConversionCodes.GRAY2BGR);
            bgrSource = convertScratch;
        }
        else if (channels != 3)
        {
            throw new ArgumentException($"Unsupported channel count: {channels}.", nameof(sourcePatch));
        }

        Cv2.Resize(bgrSource, resizedScratch, new Size(PatchWidth, PatchHeight), 0, 0, InterpolationFlags.Area);

        if (resizedScratch.IsContinuous())
        {
            Marshal.Copy(resizedScratch.Data, rawBytesScratch, 0, FeatureCount);
        }
        else
        {
            using Mat contiguous = resizedScratch.Clone();
            Marshal.Copy(contiguous.Data, rawBytesScratch, 0, FeatureCount);
        }

        double sumB = 0.0;
        double sumG = 0.0;
        double sumR = 0.0;

        for (int i = 0; i < PixelCount; i++)
        {
            int idx = i * 3;
            float b = rawBytesScratch[idx];
            float g = rawBytesScratch[idx + 1];
            float r = rawBytesScratch[idx + 2];
            destination[idx] = b;
            destination[idx + 1] = g;
            destination[idx + 2] = r;
            sumB += b;
            sumG += g;
            sumR += r;
        }

        float meanB = (float)(sumB / PixelCount);
        float meanG = (float)(sumG / PixelCount);
        float meanR = (float)(sumR / PixelCount);

        double sumSq = 0.0;
        for (int i = 0; i < PixelCount; i++)
        {
            int idx = i * 3;
            float b = destination[idx] - meanB;
            float g = destination[idx + 1] - meanG;
            float r = destination[idx + 2] - meanR;
            destination[idx] = b;
            destination[idx + 1] = g;
            destination[idx + 2] = r;
            sumSq += ((double)b * b) + ((double)g * g) + ((double)r * r);
        }

        float std = (float)Math.Sqrt(sumSq / FeatureCount);
        float denom = MathF.Max(std, MinStd);
        for (int i = 0; i < FeatureCount; i++)
        {
            destination[i] /= denom;
        }
    }

    private static IReadOnlyList<string> ReadLabelsFromMetadata(InferenceSession session, string fullPath)
    {
        if (!session.ModelMetadata.CustomMetadataMap.TryGetValue("cards", out string? cardsJson) ||
            string.IsNullOrWhiteSpace(cardsJson))
        {
            throw new InvalidDataException($"Card classifier '{Path.GetFileName(fullPath)}' is missing 'cards' metadata.");
        }

        string[]? parsed = JsonSerializer.Deserialize<string[]>(cardsJson);
        if (parsed is null || parsed.Length < 2)
        {
            throw new InvalidDataException($"Card classifier '{Path.GetFileName(fullPath)}' must define at least 2 card labels.");
        }

        HashSet<string> unique = new(StringComparer.Ordinal);
        List<string> labels = new(parsed.Length);
        for (int i = 0; i < parsed.Length; i++)
        {
            string? entry = parsed[i];
            if (string.IsNullOrWhiteSpace(entry))
            {
                throw new InvalidDataException($"Card classifier '{Path.GetFileName(fullPath)}' contains an empty card label at index {i}.");
            }

            if (!unique.Add(entry))
            {
                throw new InvalidDataException($"Card classifier '{Path.GetFileName(fullPath)}' contains duplicate card label '{entry}'.");
            }

            labels.Add(entry);
        }

        return labels;
    }
}
