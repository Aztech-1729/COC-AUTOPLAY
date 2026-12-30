using System.Buffers;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace CocAutoplay.Vision;

/// <summary>
/// A template match located inside a screen frame, with center coordinates in full-screen pixels.
/// </summary>
public readonly record struct TemplateMatch(
    string Name,
    int X,
    int Y,
    double Score,
    int Width,
    int Height);

/// <summary>
/// Thread-safe, lazy-caching OpenCV template matcher and HSV mask helper.
/// </summary>
/// <remarks>
/// Mirrors <c>farmbot/vision.py</c> conventions: templates are addressed by relative path under
/// the root directory without <c>.png</c> (e.g. <c>"buttons/attack"</c>), and a matching folder
/// (e.g. <c>"season_pass/button"</c>) expands to all <c>*.png</c> variants inside it.
/// </remarks>
public sealed class TemplateMatcher : IDisposable
{
    /// <summary>Default score threshold at which <see cref="FindBest(Mat, IEnumerable{string}, double, Rect?)"/> stops scanning remaining variants.</summary>
    public const double DefaultEarlyExitScore = 0.985;

    /// <summary>Lower HSV bound isolating the neon-green Season Pass <c>Claim!</c> lettering.</summary>
    public static readonly Scalar SeasonPassClaimHsvLow = new(42, 170, 190);

    /// <summary>Upper HSV bound isolating the neon-green Season Pass <c>Claim!</c> lettering.</summary>
    public static readonly Scalar SeasonPassClaimHsvHigh = new(75, 255, 255);

    [ThreadStatic]
    private static ThreadScratch? t_scratch;

    private readonly object _cacheLock = new();
    private readonly string _rootDirectory;
    private readonly string _rootPrefix;
    private readonly Dictionary<string, CachedTemplate> _cache = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public string RootDirectory => _rootDirectory;

    public TemplateMatcher(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _rootPrefix = _rootDirectory.EndsWith(Path.DirectorySeparatorChar) || _rootDirectory.EndsWith(Path.AltDirectorySeparatorChar)
            ? _rootDirectory
            : _rootDirectory + Path.DirectorySeparatorChar;
    }

    /// <summary>
    /// Returns <c>true</c> if at least one template PNG exists for <paramref name="name"/>.
    /// </summary>
    public bool HasTemplate(string name)
    {
        ThrowIfDisposed();
        return ResolveTemplateFiles(name).Count > 0;
    }

    /// <summary>
    /// Finds the highest-scoring occurrence of <paramref name="name"/> at or above <paramref name="threshold"/>.
    /// Returns <c>null</c> if the template is missing, the ROI is smaller than the template, or no hit meets threshold.
    /// </summary>
    public TemplateMatch? Find(
        Mat screen,
        string name,
        double threshold = 0.85,
        Rect? region = null)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ThrowIfDisposed();

        if (screen.Empty() || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        Rect roi = ClampRegion(screen, region);
        if (roi.Width <= 0 || roi.Height <= 0)
        {
            return null;
        }

        List<(string RelativeName, string FullPath)> files = ResolveTemplateFiles(name);
        if (files.Count == 0)
        {
            return null;
        }

        ThreadScratch scratch = GetScratch();
        using Mat? roiMat = region is null ? null : new Mat(screen, roi);
        Mat sourceFrame = roiMat ?? screen;
        Mat preparedScreen = EnsureBgrScratch(sourceFrame, scratch);

        TemplateMatch? best = null;
        for (int i = 0; i < files.Count; i++)
        {
            (string relName, string fullPath) = files[i];
            using TemplateLease template = AcquireTemplate(fullPath);
            TemplateMatch? hit = FindBestSingle(preparedScreen, template.Image, template.Mask, relName, roi.X, roi.Y, threshold, scratch);
            if (hit is not null && (best is null || hit.Value.Score > best.Value.Score))
            {
                best = hit;
            }
        }

        return best;
    }

    /// <summary>
    /// Finds all deduplicated matches of <paramref name="name"/> at or above <paramref name="threshold"/>,
    /// sorted descending by score with greedy IoU/distance suppression.
    /// </summary>
    public IReadOnlyList<TemplateMatch> FindAll(
        Mat screen,
        string name,
        double threshold = 0.85,
        Rect? region = null,
        int maxMatches = 20)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentOutOfRangeException.ThrowIfNegative(maxMatches);
        ThrowIfDisposed();

        if (screen.Empty() || maxMatches == 0 || string.IsNullOrWhiteSpace(name))
        {
            return [];
        }

        Rect roi = ClampRegion(screen, region);
        if (roi.Width <= 0 || roi.Height <= 0)
        {
            return [];
        }

        List<(string RelativeName, string FullPath)> files = ResolveTemplateFiles(name);
        if (files.Count == 0)
        {
            return [];
        }

        ThreadScratch scratch = GetScratch();
        using Mat? roiMat = region is null ? null : new Mat(screen, roi);
        Mat sourceFrame = roiMat ?? screen;
        Mat preparedScreen = EnsureBgrScratch(sourceFrame, scratch);

        List<TemplateMatch> candidates = [];
        for (int i = 0; i < files.Count; i++)
        {
            (string relName, string fullPath) = files[i];
            using TemplateLease template = AcquireTemplate(fullPath);
            CollectMatchesSingle(preparedScreen, template.Image, template.Mask, relName, roi.X, roi.Y, threshold, candidates, scratch);
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        return SuppressDuplicates(candidates, maxMatches);
    }

    /// <summary>
    /// Searches multiple template names and returns the single highest-scoring match meeting <paramref name="threshold"/>,
    /// exiting early when a match reaches <see cref="DefaultEarlyExitScore"/>.
    /// </summary>
    public TemplateMatch? FindBest(
        Mat screen,
        IEnumerable<string> names,
        double threshold = 0.85,
        Rect? region = null)
        => FindBest(screen, names, threshold, region, DefaultEarlyExitScore);

    /// <summary>
    /// Searches multiple template names and returns the single highest-scoring match meeting <paramref name="threshold"/>,
    /// exiting early as soon as a match reaches <paramref name="earlyExitScore"/>.
    /// </summary>
    public TemplateMatch? FindBest(
        Mat screen,
        IEnumerable<string> names,
        double threshold,
        Rect? region,
        double earlyExitScore)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(names);
        ThrowIfDisposed();

        if (screen.Empty())
        {
            return null;
        }

        Rect roi = ClampRegion(screen, region);
        if (roi.Width <= 0 || roi.Height <= 0)
        {
            return null;
        }

        ThreadScratch scratch = GetScratch();
        using Mat? roiMat = region is null ? null : new Mat(screen, roi);
        Mat sourceFrame = roiMat ?? screen;
        Mat preparedScreen = EnsureBgrScratch(sourceFrame, scratch);

        TemplateMatch? best = null;
        foreach (string name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            List<(string RelativeName, string FullPath)> files = ResolveTemplateFiles(name);
            for (int i = 0; i < files.Count; i++)
            {
                (string relName, string fullPath) = files[i];
                using TemplateLease template = AcquireTemplate(fullPath);
                TemplateMatch? hit = FindBestSingle(preparedScreen, template.Image, template.Mask, relName, roi.X, roi.Y, threshold, scratch);
                if (hit is not null && (best is null || hit.Value.Score > best.Value.Score))
                {
                    best = hit;
                    if (best.Value.Score >= earlyExitScore)
                    {
                        return best;
                    }
                }
            }
        }

        return best;
    }

    /// <summary>
    /// Computes the fraction (0.0 to 1.0) of pixels within <paramref name="region"/> whose HSV value
    /// falls inside <c>[lower, upper]</c>. Supports hue wrap-around when <c>lower.Val0 &gt; upper.Val0</c>.
    /// </summary>
    public static double ComputeHsvMaskRatio(
        Mat screen,
        Scalar lower,
        Scalar upper,
        Rect? region = null)
    {
        ArgumentNullException.ThrowIfNull(screen);

        if (screen.Empty())
        {
            return 0.0;
        }

        Rect roi = ClampRegion(screen, region);
        if (roi.Width <= 0 || roi.Height <= 0)
        {
            return 0.0;
        }

        ThreadScratch scratch = GetScratch();
        using Mat? roiMat = region is null ? null : new Mat(screen, roi);
        Mat sourceFrame = roiMat ?? screen;
        Mat bgr = EnsureBgrScratch(sourceFrame, scratch);

        Mat hsv = scratch.Hsv;
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);

        Mat mask = scratch.Mask;
        int matched;
        if (lower.Val0 <= upper.Val0)
        {
            Cv2.InRange(hsv, lower, upper, mask);
            matched = Cv2.CountNonZero(mask);
        }
        else
        {
            // Wrap-around hues (e.g. hue >= 172 or hue <= 8) are strictly disjoint when lower.Val0 > upper.Val0,
            // so reusing a single mask buffer avoids extra allocations and a full-frame BitwiseOr pass.
            Cv2.InRange(hsv, lower, new Scalar(180, upper.Val1, upper.Val2, upper.Val3), mask);
            matched = Cv2.CountNonZero(mask);
            Cv2.InRange(hsv, new Scalar(0, lower.Val1, lower.Val2, lower.Val3), upper, mask);
            matched += Cv2.CountNonZero(mask);
        }

        double total = (double)roi.Width * roi.Height;
        return total <= 0.0 ? 0.0 : matched / total;
    }

    /// <summary>
    /// Decodes PNG byte buffers for screen and template and returns the best <c>CCoeffNormed</c> match
    /// at or above <paramref name="threshold"/>.
    /// </summary>
    public static TemplateMatch? MatchBytes(
        byte[] screenPng,
        byte[] templatePng,
        string name,
        double threshold = 0.85)
    {
        ArgumentNullException.ThrowIfNull(screenPng);
        ArgumentNullException.ThrowIfNull(templatePng);

        if (screenPng.Length == 0 || templatePng.Length == 0)
        {
            return null;
        }

        using Mat screen = Cv2.ImDecode(screenPng, ImreadModes.Color);
        using Mat rawTemplate = Cv2.ImDecode(templatePng, ImreadModes.Unchanged);
        if (screen.Empty() || rawTemplate.Empty())
        {
            return null;
        }

        (Mat templateBgr, Mat? mask) = PrepareTemplate(rawTemplate);
        using (templateBgr)
        using (mask)
        {
            ThreadScratch scratch = GetScratch();
            Mat preparedScreen = EnsureBgrScratch(screen, scratch);
            return FindBestSingle(preparedScreen, templateBgr, mask, name, offsetX: 0, offsetY: 0, threshold, scratch);
        }
    }

    public void Dispose()
    {
        lock (_cacheLock)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            foreach (CachedTemplate entry in _cache.Values)
            {
                entry.Release();
            }

            _cache.Clear();
        }
    }

    private static ThreadScratch GetScratch() => t_scratch ??= new ThreadScratch();

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
    }

    private List<(string RelativeName, string FullPath)> ResolveTemplateFiles(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return [];
        }

        string normalized = name.Trim().Replace('\\', '/').TrimStart('/');
        if (normalized.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }

        if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized))
        {
            return [];
        }

        string candidateBase = Path.GetFullPath(Path.Combine(_rootDirectory, normalized.Replace('/', Path.DirectorySeparatorChar)));
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!candidateBase.StartsWith(_rootPrefix, pathComparison))
        {
            return [];
        }

        List<(string RelativeName, string FullPath)> found = [];
        string directFile = candidateBase + ".png";
        if (File.Exists(directFile))
        {
            found.Add((ToRelativeName(directFile), directFile));
        }

        if (Directory.Exists(candidateBase))
        {
            string[] variantFiles = Directory.GetFiles(candidateBase, "*.png", SearchOption.TopDirectoryOnly);
            Array.Sort(variantFiles, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < variantFiles.Length; i++)
            {
                string full = Path.GetFullPath(variantFiles[i]);
                if (full.StartsWith(_rootPrefix, pathComparison))
                {
                    found.Add((ToRelativeName(full), full));
                }
            }
        }

        return found;
    }

    private string ToRelativeName(string fullPath)
    {
        string rel = Path.GetRelativePath(_rootDirectory, fullPath).Replace('\\', '/');
        return rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? rel[..^4] : rel;
    }

    private TemplateLease AcquireTemplate(string fullPath)
    {
        DateTime writeTimeUtc = File.GetLastWriteTimeUtc(fullPath);

        lock (_cacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_cache.TryGetValue(fullPath, out CachedTemplate? cached) || cached.LastWriteTimeUtc != writeTimeUtc)
            {
                using Mat raw = Cv2.ImRead(fullPath, ImreadModes.Unchanged);
                if (raw.Empty())
                {
                    throw new InvalidDataException($"Failed to decode template PNG '{fullPath}'.");
                }

                (Mat image, Mat? mask) = PrepareTemplate(raw);
                var replacement = new CachedTemplate(writeTimeUtc, image, mask);
                replacement.AddRef(); // Caller lease ref; initial ref (1) belongs to _cache.
                _cache[fullPath] = replacement;
                cached?.Release();
                return new TemplateLease(replacement);
            }

            cached.AddRef();
            return new TemplateLease(cached);
        }
    }

    private static (Mat Image, Mat? Mask) PrepareTemplate(Mat raw)
    {
        if (raw.Channels() == 1)
        {
            var bgr = new Mat();
            Cv2.CvtColor(raw, bgr, ColorConversionCodes.GRAY2BGR);
            return (bgr, null);
        }

        if (raw.Channels() == 4)
        {
            Mat[] channels = Cv2.Split(raw);
            try
            {
                Mat alpha = channels[3];
                Cv2.MinMaxLoc(alpha, out double minAlpha, out _);

                Mat? mask = null;
                if (minAlpha < 255.0)
                {
                    using var binaryAlpha = new Mat();
                    Cv2.Threshold(alpha, binaryAlpha, 0, 255, ThresholdTypes.Binary);
                    mask = new Mat();
                    Cv2.Merge([binaryAlpha, binaryAlpha, binaryAlpha], mask);
                }

                var bgr = new Mat();
                Cv2.Merge([channels[0], channels[1], channels[2]], bgr);
                return (bgr, mask);
            }
            finally
            {
                foreach (Mat ch in channels)
                {
                    ch.Dispose();
                }
            }
        }

        return (raw.Clone(), null);
    }

    private static Mat EnsureBgrScratch(Mat mat, ThreadScratch scratch)
    {
        int channels = mat.Channels();
        if (channels == 3)
        {
            return mat;
        }

        Mat bgr = scratch.Bgr;
        if (channels == 4)
        {
            Cv2.CvtColor(mat, bgr, ColorConversionCodes.BGRA2BGR);
        }
        else if (channels == 1)
        {
            Cv2.CvtColor(mat, bgr, ColorConversionCodes.GRAY2BGR);
        }
        else
        {
            throw new ArgumentException($"Unsupported channel count: {channels}.", nameof(mat));
        }

        return bgr;
    }

    private static Rect ClampRegion(Mat screen, Rect? region)
    {
        if (region is null)
        {
            return new Rect(0, 0, screen.Cols, screen.Rows);
        }

        Rect r = region.Value;
        if (r.Width <= 0 || r.Height <= 0)
        {
            return new Rect(0, 0, 0, 0);
        }

        long x0 = Math.Max(0L, r.X);
        long y0 = Math.Max(0L, r.Y);
        long x1 = Math.Min(screen.Cols, (long)r.X + r.Width);
        long y1 = Math.Min(screen.Rows, (long)r.Y + r.Height);

        if (x1 <= x0 || y1 <= y0)
        {
            return new Rect(0, 0, 0, 0);
        }

        return new Rect((int)x0, (int)y0, (int)(x1 - x0), (int)(y1 - y0));
    }

    private static TemplateMatch? FindBestSingle(
        Mat screen,
        Mat template,
        Mat? mask,
        string name,
        int offsetX,
        int offsetY,
        double threshold,
        ThreadScratch scratch)
    {
        if (screen.Rows < template.Rows || screen.Cols < template.Cols)
        {
            return null;
        }

        Mat scores = scratch.Scores;
        MatchTemplateCore(screen, template, mask, scores);

        Cv2.MinMaxLoc(scores, out _, out double maxVal, out _, out Point maxLoc);
        if (!double.IsFinite(maxVal) ||
            maxLoc.X < 0 || maxLoc.Y < 0 ||
            maxLoc.X >= scores.Cols || maxLoc.Y >= scores.Rows ||
            !float.IsFinite(scores.At<float>(maxLoc.Y, maxLoc.X)))
        {
            return FindBestFiniteFallback(scores, name, offsetX, offsetY, template.Cols, template.Rows, threshold, scratch);
        }

        if (maxVal < threshold)
        {
            return null;
        }

        return new TemplateMatch(
            name,
            offsetX + maxLoc.X + (template.Cols / 2),
            offsetY + maxLoc.Y + (template.Rows / 2),
            maxVal,
            template.Cols,
            template.Rows);
    }

    private static TemplateMatch? FindBestFiniteFallback(
        Mat scores,
        string name,
        int offsetX,
        int offsetY,
        int templateCols,
        int templateRows,
        double threshold,
        ThreadScratch scratch)
    {
        int rows = scores.Rows;
        int cols = scores.Cols;
        int total = rows * cols;
        float[] buffer = ArrayPool<float>.Shared.Rent(total);
        try
        {
            CopyScoresInto(scores, buffer, total, scratch);

            double bestScore = double.NegativeInfinity;
            int bestX = 0;
            int bestY = 0;

            for (int y = 0; y < rows; y++)
            {
                int rowOffset = y * cols;
                for (int x = 0; x < cols; x++)
                {
                    float s = buffer[rowOffset + x];
                    if (!float.IsFinite(s))
                    {
                        continue;
                    }

                    if (s > bestScore)
                    {
                        bestScore = s;
                        bestX = x;
                        bestY = y;
                    }
                }
            }

            if (bestScore < threshold)
            {
                return null;
            }

            return new TemplateMatch(
                name,
                offsetX + bestX + (templateCols / 2),
                offsetY + bestY + (templateRows / 2),
                bestScore,
                templateCols,
                templateRows);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private static void CollectMatchesSingle(
        Mat screen,
        Mat template,
        Mat? mask,
        string name,
        int offsetX,
        int offsetY,
        double threshold,
        List<TemplateMatch> output,
        ThreadScratch scratch)
    {
        if (screen.Rows < template.Rows || screen.Cols < template.Cols)
        {
            return;
        }

        Mat scores = scratch.Scores;
        MatchTemplateCore(screen, template, mask, scores);

        Cv2.MinMaxLoc(scores, out _, out double maxVal, out _, out Point maxLoc);
        if (double.IsFinite(maxVal) &&
            maxLoc.X >= 0 && maxLoc.Y >= 0 &&
            maxLoc.X < scores.Cols && maxLoc.Y < scores.Rows &&
            float.IsFinite(scores.At<float>(maxLoc.Y, maxLoc.X)) &&
            maxVal < threshold)
        {
            return;
        }

        int rows = scores.Rows;
        int cols = scores.Cols;
        int total = rows * cols;
        float[] buffer = ArrayPool<float>.Shared.Rent(total);
        try
        {
            CopyScoresInto(scores, buffer, total, scratch);
            int halfW = template.Cols / 2;
            int halfH = template.Rows / 2;

            for (int y = 0; y < rows; y++)
            {
                int rowOffset = y * cols;
                for (int x = 0; x < cols; x++)
                {
                    float s = buffer[rowOffset + x];
                    if (!float.IsFinite(s) || s < threshold)
                    {
                        continue;
                    }

                    output.Add(new TemplateMatch(
                        name,
                        offsetX + x + halfW,
                        offsetY + y + halfH,
                        s,
                        template.Cols,
                        template.Rows));
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private static void MatchTemplateCore(Mat screen, Mat template, Mat? mask, Mat destination)
    {
        if (mask is not null)
        {
            Cv2.MatchTemplate(screen, template, destination, TemplateMatchModes.CCoeffNormed, mask);
        }
        else
        {
            Cv2.MatchTemplate(screen, template, destination, TemplateMatchModes.CCoeffNormed);
        }
    }

    private static void CopyScoresInto(Mat scores, float[] destination, int total, ThreadScratch scratch)
    {
        if (scores.IsContinuous())
        {
            Marshal.Copy(scores.Data, destination, 0, total);
        }
        else
        {
            Mat contiguous = scratch.ContiguousScores;
            scores.CopyTo(contiguous);
            Marshal.Copy(contiguous.Data, destination, 0, total);
        }
    }

    private static IReadOnlyList<TemplateMatch> SuppressDuplicates(List<TemplateMatch> candidates, int maxMatches)
    {
        candidates.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = string.Compare(a.Name, b.Name, StringComparison.Ordinal);
            if (cmp != 0) return cmp;
            cmp = a.Y.CompareTo(b.Y);
            if (cmp != 0) return cmp;
            return a.X.CompareTo(b.X);
        });

        List<TemplateMatch> kept = new(Math.Min(candidates.Count, maxMatches));
        for (int i = 0; i < candidates.Count && kept.Count < maxMatches; i++)
        {
            TemplateMatch candidate = candidates[i];
            bool suppressed = false;

            for (int j = 0; j < kept.Count; j++)
            {
                TemplateMatch existing = kept[j];
                int minSide = Math.Min(Math.Min(candidate.Width, candidate.Height), Math.Min(existing.Width, existing.Height));
                int spacing = Math.Max(1, minSide / 2);

                if (Math.Abs(candidate.X - existing.X) < spacing && Math.Abs(candidate.Y - existing.Y) < spacing)
                {
                    suppressed = true;
                    break;
                }

                if (ComputeIoU(candidate, existing) >= 0.3)
                {
                    suppressed = true;
                    break;
                }
            }

            if (!suppressed)
            {
                kept.Add(candidate);
            }
        }

        return kept;
    }

    private static double ComputeIoU(TemplateMatch a, TemplateMatch b)
    {
        double aLeft = a.X - (a.Width * 0.5);
        double aTop = a.Y - (a.Height * 0.5);
        double aRight = aLeft + a.Width;
        double aBottom = aTop + a.Height;

        double bLeft = b.X - (b.Width * 0.5);
        double bTop = b.Y - (b.Height * 0.5);
        double bRight = bLeft + b.Width;
        double bBottom = bTop + b.Height;

        double interW = Math.Max(0.0, Math.Min(aRight, bRight) - Math.Max(aLeft, bLeft));
        double interH = Math.Max(0.0, Math.Min(aBottom, bBottom) - Math.Max(aTop, bTop));
        double interArea = interW * interH;
        if (interArea <= 0.0)
        {
            return 0.0;
        }

        double unionArea = ((double)a.Width * a.Height) + ((double)b.Width * b.Height) - interArea;
        return unionArea <= 0.0 ? 0.0 : interArea / unionArea;
    }

    private sealed class ThreadScratch
    {
        private Mat? _scores;
        private Mat? _contiguousScores;
        private Mat? _bgr;
        private Mat? _hsv;
        private Mat? _mask;

        public Mat Scores => _scores ??= new Mat();
        public Mat ContiguousScores => _contiguousScores ??= new Mat();
        public Mat Bgr => _bgr ??= new Mat();
        public Mat Hsv => _hsv ??= new Mat();
        public Mat Mask => _mask ??= new Mat();
    }

    private sealed class CachedTemplate(DateTime lastWriteTimeUtc, Mat image, Mat? mask)
    {
        private int _refCount = 1;

        public DateTime LastWriteTimeUtc { get; } = lastWriteTimeUtc;
        public Mat Image { get; } = image;
        public Mat? Mask { get; } = mask;

        // Caller must hold _cacheLock while the entry is still resident in _cache (_refCount >= 1).
        public void AddRef() => Interlocked.Increment(ref _refCount);

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                Image.Dispose();
                Mask?.Dispose();
            }
        }
    }

    private readonly struct TemplateLease(CachedTemplate entry) : IDisposable
    {
        public Mat Image => entry.Image;
        public Mat? Mask => entry.Mask;

        public void Dispose() => entry.Release();
    }
}
