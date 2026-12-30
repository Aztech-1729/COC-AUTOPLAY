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
    /// <summary>Lower HSV bound isolating the neon-green Season Pass <c>Claim!</c> lettering.</summary>
    public static readonly Scalar SeasonPassClaimHsvLow = new(42, 170, 190);

    /// <summary>Upper HSV bound isolating the neon-green Season Pass <c>Claim!</c> lettering.</summary>
    public static readonly Scalar SeasonPassClaimHsvHigh = new(75, 255, 255);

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

        using Mat roiMat = new(screen, roi);
        using Mat preparedScreen = EnsureMatchableFrame(roiMat);

        TemplateMatch? best = null;
        foreach ((string relName, string fullPath) in files)
        {
            using ClonedTemplate template = LoadTemplateClone(fullPath);
            TemplateMatch? hit = FindBestSingle(preparedScreen, template.Image, template.Mask, relName, roi.X, roi.Y, threshold);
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

        using Mat roiMat = new(screen, roi);
        using Mat preparedScreen = EnsureMatchableFrame(roiMat);

        List<TemplateMatch> candidates = [];
        foreach ((string relName, string fullPath) in files)
        {
            using ClonedTemplate template = LoadTemplateClone(fullPath);
            CollectMatchesSingle(preparedScreen, template.Image, template.Mask, relName, roi.X, roi.Y, threshold, candidates);
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        return SuppressDuplicates(candidates, maxMatches);
    }

    /// <summary>
    /// Searches multiple template names and returns the single highest-scoring match meeting <paramref name="threshold"/>.
    /// </summary>
    public TemplateMatch? FindBest(
        Mat screen,
        IEnumerable<string> names,
        double threshold = 0.85,
        Rect? region = null)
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

        using Mat roiMat = new(screen, roi);
        using Mat preparedScreen = EnsureMatchableFrame(roiMat);

        TemplateMatch? best = null;
        foreach (string name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            List<(string RelativeName, string FullPath)> files = ResolveTemplateFiles(name);
            foreach ((string relName, string fullPath) in files)
            {
                using ClonedTemplate template = LoadTemplateClone(fullPath);
                TemplateMatch? hit = FindBestSingle(preparedScreen, template.Image, template.Mask, relName, roi.X, roi.Y, threshold);
                if (hit is not null && (best is null || hit.Value.Score > best.Value.Score))
                {
                    best = hit;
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

        using Mat roiMat = new(screen, roi);
        using Mat bgr = EnsureBgr(roiMat);
        using Mat hsv = new();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);

        using Mat mask = new();
        if (lower.Val0 <= upper.Val0)
        {
            Cv2.InRange(hsv, lower, upper, mask);
        }
        else
        {
            // Support wrap-around hues such as red badges (e.g. hue >= 172 or hue <= 8).
            using Mat highBand = new();
            using Mat lowBand = new();
            Cv2.InRange(hsv, lower, new Scalar(180, upper.Val1, upper.Val2, upper.Val3), highBand);
            Cv2.InRange(hsv, new Scalar(0, lower.Val1, lower.Val2, lower.Val3), upper, lowBand);
            Cv2.BitwiseOr(highBand, lowBand, mask);
        }

        int matched = Cv2.CountNonZero(mask);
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
        using (Mat preparedScreen = EnsureMatchableFrame(screen))
        {
            return FindBestSingle(preparedScreen, templateBgr, mask, name, offsetX: 0, offsetY: 0, threshold);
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

            _disposed = true;
            foreach (CachedTemplate entry in _cache.Values)
            {
                entry.Dispose();
            }

            _cache.Clear();
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_cacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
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
            foreach (string file in variantFiles)
            {
                string full = Path.GetFullPath(file);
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

    private ClonedTemplate LoadTemplateClone(string fullPath)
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
                cached?.Dispose();
                _cache[fullPath] = replacement;
                cached = replacement;
            }

            return new ClonedTemplate(cached.Image.Clone(), cached.Mask?.Clone());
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

    private static Mat EnsureMatchableFrame(Mat mat) => EnsureBgr(mat);

    private static Mat EnsureBgr(Mat mat)
    {
        if (mat.Channels() == 3)
        {
            return mat.Clone();
        }

        var bgr = new Mat();
        if (mat.Channels() == 4)
        {
            Cv2.CvtColor(mat, bgr, ColorConversionCodes.BGRA2BGR);
        }
        else if (mat.Channels() == 1)
        {
            Cv2.CvtColor(mat, bgr, ColorConversionCodes.GRAY2BGR);
        }
        else
        {
            throw new ArgumentException($"Unsupported channel count: {mat.Channels()}.", nameof(mat));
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
        double threshold)
    {
        if (screen.Rows < template.Rows || screen.Cols < template.Cols)
        {
            return null;
        }

        using Mat scores = new();
        MatchTemplateCore(screen, template, mask, scores);

        int rows = scores.Rows;
        int cols = scores.Cols;
        float[] buffer = ReadScores(scores);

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
            offsetX + bestX + (template.Cols / 2),
            offsetY + bestY + (template.Rows / 2),
            bestScore,
            template.Cols,
            template.Rows);
    }

    private static void CollectMatchesSingle(
        Mat screen,
        Mat template,
        Mat? mask,
        string name,
        int offsetX,
        int offsetY,
        double threshold,
        List<TemplateMatch> output)
    {
        if (screen.Rows < template.Rows || screen.Cols < template.Cols)
        {
            return;
        }

        using Mat scores = new();
        MatchTemplateCore(screen, template, mask, scores);

        int rows = scores.Rows;
        int cols = scores.Cols;
        float[] buffer = ReadScores(scores);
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

    private static float[] ReadScores(Mat scores)
    {
        int total = scores.Rows * scores.Cols;
        float[] buffer = new float[total];
        if (scores.IsContinuous())
        {
            Marshal.Copy(scores.Data, buffer, 0, total);
        }
        else
        {
            using Mat contiguous = scores.Clone();
            Marshal.Copy(contiguous.Data, buffer, 0, total);
        }

        return buffer;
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

    private sealed class CachedTemplate(DateTime lastWriteTimeUtc, Mat image, Mat? mask) : IDisposable
    {
        public DateTime LastWriteTimeUtc { get; } = lastWriteTimeUtc;
        public Mat Image { get; } = image;
        public Mat? Mask { get; } = mask;

        public void Dispose()
        {
            Image.Dispose();
            Mask?.Dispose();
        }
    }

    private readonly struct ClonedTemplate(Mat image, Mat? mask) : IDisposable
    {
        public Mat Image { get; } = image;
        public Mat? Mask { get; } = mask;

        public void Dispose()
        {
            Image.Dispose();
            Mask?.Dispose();
        }
    }
}
