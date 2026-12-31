using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OpenCvSharp;

namespace CocAutoplay.Vision;

/// <summary>
/// A loaded glyph mask template (e.g. from <c>templates/fonts/loot/*.png</c>).
/// </summary>
public sealed record GlyphTemplate(char Character, Mat Mask) : IDisposable
{
    public void Dispose() => Mask.Dispose();
}

/// <summary>
/// Pure C# loot text parser and template/mask-based digit reader matching <c>farmbot/text.py</c>
/// conventions without spawning PowerShell or external OCR subprocesses.
/// </summary>
public static class LootDigitReader
{
    public const int GlyphBoxWidth = 12;
    public const int GlyphBoxHeight = 18;
    public const int DefaultMaxSaturation = 70;
    public const int DefaultMinValue = 190;
    public const int DefaultMinArea = 8;
    public const double DefaultMinHeightRatio = 0.6;
    public const double DefaultBaselineShare = 0.25;
    public const double DefaultTallerShare = 1.4;
    public const double DefaultJoinedWidthRatio = 1.3;
    public const double DefaultDigitWidthRatio = 0.8;
    public const double DefaultMinGlyphScore = 0.45;

    private const int ParseStackAllocLimit = 64;

    /// <summary>
    /// Parses loot strings such as <c>"1 234 567"</c>, <c>"1,234,567"</c>, <c>"12.5k"</c>,
    /// <c>"9.2M"</c>, <c>"1.5B"</c>, and common OCR quirks (<c>O-&gt;0</c>, <c>l/I/|-&gt;1</c>,
    /// <c>S-&gt;5</c>, <c>Z-&gt;2</c>, non-suffix <c>B-&gt;8</c>) into a non-negative integer.
    /// Returns <c>null</c> when input is empty, negative, malformed, or overflows <see cref="long"/>.
    /// </summary>
    public static long? ParseLootText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        if (span.IsEmpty)
        {
            return null;
        }

        // Strip leading '+' (accepted), reject negative signs cleanly.
        if (span[0] is '-' or '\u2212')
        {
            return null;
        }

        if (span[0] == '+')
        {
            span = span[1..].TrimStart();
        }

        // Strip trailing punctuation artifacts such as '!' or ':' from OCR.
        while (!span.IsEmpty && span[^1] is '!' or ':' or ';')
        {
            span = span[..^1];
        }

        if (span.IsEmpty)
        {
            return null;
        }

        // Extract magnitude suffix BEFORE OCR letter normalization so 'B' -> 1_000_000_000 isn't turned into '8'.
        decimal multiplier = 1m;
        bool hasSuffix = false;
        char last = span[^1];
        if (last is 'k' or 'K')
        {
            multiplier = 1_000m;
            hasSuffix = true;
            span = span[..^1].TrimEnd();
        }
        else if (last is 'm' or 'M')
        {
            multiplier = 1_000_000m;
            hasSuffix = true;
            span = span[..^1].TrimEnd();
        }
        else if (last is 'b' or 'B')
        {
            multiplier = 1_000_000_000m;
            hasSuffix = true;
            span = span[..^1].TrimEnd();
        }

        if (span.IsEmpty)
        {
            return null;
        }

        char[]? rented = null;
        Span<char> buffer = span.Length <= ParseStackAllocLimit
            ? stackalloc char[ParseStackAllocLimit]
            : (rented = ArrayPool<char>.Shared.Rent(span.Length));

        try
        {
            // Single pass: verify at least one genuine ASCII digit exists (so words like "OK"/"SO"
            // are never misread as numbers), normalize OCR look-alikes, and count separators.
            bool hasRealDigit = false;
            int dotCount = 0;
            int commaCount = 0;
            int len = 0;

            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (char.IsAsciiDigit(c))
                {
                    hasRealDigit = true;
                    buffer[len++] = c;
                    continue;
                }

                if (c == '.')
                {
                    dotCount++;
                    buffer[len++] = c;
                    continue;
                }

                if (c == ',')
                {
                    commaCount++;
                    buffer[len++] = c;
                    continue;
                }

                if (char.IsWhiteSpace(c) || c == '\u00A0' || c == '\u202F' || c == '\'' || c == '_')
                {
                    // Thousands / OCR spacing separators.
                    continue;
                }

                switch (c)
                {
                    case 'O':
                    case 'o':
                        buffer[len++] = '0';
                        break;
                    case 'I':
                    case 'i':
                    case 'l':
                    case '|':
                        buffer[len++] = '1';
                        break;
                    case 'Z':
                    case 'z':
                        buffer[len++] = '2';
                        break;
                    case 'S':
                    case 's':
                        buffer[len++] = '5';
                        break;
                    case 'B':
                        buffer[len++] = '8';
                        break;
                    default:
                        return null;
                }
            }

            if (!hasRealDigit || len == 0)
            {
                return null;
            }

            Span<char> token = buffer[..len];
            if (hasSuffix)
            {
                return ParseWithSuffix(token, dotCount, commaCount, multiplier);
            }

            return ParseInteger(token, dotCount, commaCount);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Trims zero/background rows and columns surrounding foreground pixels (<c>&gt; threshold</c>).
    /// Returns a cloned empty <see cref="Mat"/> when the input is empty or contains no foreground pixels.
    /// </summary>
    public static Mat StripPadding(Mat mask, byte threshold = 127)
    {
        ArgumentNullException.ThrowIfNull(mask);

        if (mask.Empty())
        {
            return new Mat();
        }

        using Mat gray = ToGrayscale(mask);
        int rows = gray.Rows;
        int cols = gray.Cols;
        int minX = cols;
        int minY = rows;
        int maxX = -1;
        int maxY = -1;

        byte[] pixels = ReadBytes(gray);
        for (int y = 0; y < rows; y++)
        {
            int rowOffset = y * cols;
            for (int x = 0; x < cols; x++)
            {
                if (pixels[rowOffset + x] > threshold)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return new Mat();
        }

        var crop = new Rect(minX, minY, maxX - minX + 1, maxY - minY + 1);
        return new Mat(gray, crop).Clone();
    }

    /// <summary>
    /// Loads glyph PNGs from a font folder such as <c>templates/fonts/loot</c> using the
    /// <c>farmbot/text.py</c> naming convention (<c>7.png</c>, <c>7_2.png</c> -&gt; <c>'7'</c>).
    /// Callers own disposal of the returned <see cref="GlyphTemplate"/> instances.
    /// </summary>
    public static IReadOnlyList<GlyphTemplate> LoadGlyphTemplates(string fontDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fontDirectory);
        string fullDir = Path.GetFullPath(fontDirectory);
        if (!Directory.Exists(fullDir))
        {
            throw new DirectoryNotFoundException($"Font directory not found: {fullDir}");
        }

        string[] files = Directory.GetFiles(fullDir, "*.png", SearchOption.TopDirectoryOnly);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);

        List<GlyphTemplate> templates = [];
        foreach (string file in files)
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            string label = stem.Split('_')[0];
            if (label.Length != 1)
            {
                continue;
            }

            Mat mask = Cv2.ImRead(file, ImreadModes.Grayscale);
            if (mask.Empty())
            {
                mask.Dispose();
                continue;
            }

            templates.Add(new GlyphTemplate(label[0], mask));
        }

        return templates;
    }

    /// <summary>
    /// Reads digits left-to-right from a BGR screen crop or binary mask using single-variant templates.
    /// </summary>
    public static string ReadDigitsFromTemplates(
        Mat image,
        IReadOnlyDictionary<char, Mat> templates,
        double minScore = DefaultMinGlyphScore,
        bool isBinaryMask = false)
    {
        ArgumentNullException.ThrowIfNull(templates);

        var list = new List<GlyphTemplate>(templates.Count);
        foreach ((char ch, Mat mask) in templates)
        {
            list.Add(new GlyphTemplate(ch, mask));
        }

        // Caller retains ownership of Mats inside the dictionary; do not dispose list entries.
        return ReadDigitsFromTemplatesCore(image, list, minScore, isBinaryMask);
    }

    /// <summary>
    /// Reads digits left-to-right from a BGR screen crop or binary mask using multi-variant glyph templates.
    /// </summary>
    public static string ReadDigitsFromTemplates(
        Mat image,
        IReadOnlyList<GlyphTemplate> templates,
        double minScore = DefaultMinGlyphScore,
        bool isBinaryMask = false)
    {
        ArgumentNullException.ThrowIfNull(templates);
        return ReadDigitsFromTemplatesCore(image, templates, minScore, isBinaryMask);
    }

    /// <summary>
    /// Reads digits from <paramref name="image"/> and parses them as a non-negative integer via <see cref="ParseLootText"/>.
    /// </summary>
    public static long? ReadLootFromTemplates(
        Mat image,
        IReadOnlyList<GlyphTemplate> templates,
        double minScore = DefaultMinGlyphScore,
        bool isBinaryMask = false)
    {
        string text = ReadDigitsFromTemplates(image, templates, minScore, isBinaryMask);
        return ParseLootText(text);
    }

    private static long? ParseWithSuffix(Span<char> token, int dotCount, int commaCount, decimal multiplier)
    {
        ReadOnlySpan<char> decimalToken;
        if (dotCount + commaCount == 0)
        {
            decimalToken = token;
        }
        else if (dotCount == 1 && commaCount == 0)
        {
            // Reject trailing decimal dot (e.g. "12.k").
            if (token[^1] == '.')
            {
                return null;
            }

            decimalToken = token;
        }
        else if (commaCount == 1 && dotCount == 0)
        {
            // Reject trailing comma (e.g. "12,k").
            if (token[^1] == ',')
            {
                return null;
            }

            // "1,500k" -> thousands separator; "12,5k" / "12,75k" -> decimal comma.
            int commaIdx = token.IndexOf(',');
            int digitsAfter = token.Length - commaIdx - 1;
            int digitsBefore = commaIdx;
            if (digitsAfter == 3 && digitsBefore is >= 1 and <= 3)
            {
                token[(commaIdx + 1)..].CopyTo(token[commaIdx..]);
                decimalToken = token[..(token.Length - 1)];
            }
            else
            {
                token[commaIdx] = '.';
                decimalToken = token;
            }
        }
        else if (dotCount > 1 && commaCount == 0)
        {
            // Multiple dots without commas are only valid as strict thousands grouping (e.g. "1.234.567k").
            // Rejects malformed forms such as "12..5k", "1.2.3k", and "1.234.5k".
            if (!IsValidThousandsGrouped(token, '.', requireShortFirstGroup: true))
            {
                return null;
            }

            int outLen = StripCharInPlace(token, '.');
            decimalToken = token[..outLen];
        }
        else if (commaCount > 1 && dotCount == 0)
        {
            // Multiple commas without dots are only valid as strict thousands grouping (e.g. "1,234,567k").
            if (!IsValidThousandsGrouped(token, ',', requireShortFirstGroup: true))
            {
                return null;
            }

            int outLen = StripCharInPlace(token, ',');
            decimalToken = token[..outLen];
        }
        else
        {
            // Mixed dots and commas (e.g. "1,234.5k" or "1.234,50M"): last separator must be a decimal
            // separator with 1-2 trailing digits, and the integer part must use strict grouping with the other separator.
            int lastDot = token.LastIndexOf('.');
            int lastComma = token.LastIndexOf(',');
            int lastSep = Math.Max(lastDot, lastComma);
            char groupSep = lastDot > lastComma ? ',' : '.';
            ReadOnlySpan<char> intPart = token[..lastSep];
            int fracStart = lastSep + 1;
            int fracLen = token.Length - fracStart;
            if (fracLen is < 1 or > 2 || !IsValidThousandsGrouped(intPart, groupSep, requireShortFirstGroup: true))
            {
                return null;
            }

            int write = 0;
            for (int i = 0; i < lastSep; i++)
            {
                char c = token[i];
                if (c != groupSep)
                {
                    token[write++] = c;
                }
            }

            token[write++] = '.';
            token.Slice(fracStart, fracLen).CopyTo(token.Slice(write, fracLen));
            decimalToken = token[..(write + fracLen)];
        }

        if (!decimal.TryParse(decimalToken, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value))
        {
            return null;
        }

        try
        {
            decimal scaled = decimal.Round(value * multiplier, 0, MidpointRounding.AwayFromZero);
            if (scaled < 0m || scaled > long.MaxValue)
            {
                return null;
            }

            return (long)scaled;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static long? ParseInteger(Span<char> token, int dotCount, int commaCount)
    {
        if (dotCount > 0 && commaCount > 0)
        {
            return null;
        }

        if (dotCount > 0 && !IsValidThousandsGrouped(token, '.', requireShortFirstGroup: false))
        {
            return null;
        }

        if (commaCount > 0 && !IsValidThousandsGrouped(token, ',', requireShortFirstGroup: false))
        {
            return null;
        }

        int len = token.Length;
        if (dotCount > 0)
        {
            len = StripCharInPlace(token, '.');
        }
        else if (commaCount > 0)
        {
            len = StripCharInPlace(token, ',');
        }

        if (len == 0)
        {
            return null;
        }

        return long.TryParse(token[..len], NumberStyles.None, CultureInfo.InvariantCulture, out long result)
            ? result
            : null;
    }

    private static int StripCharInPlace(Span<char> span, char remove)
    {
        int write = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c != remove)
            {
                span[write++] = c;
            }
        }

        return write;
    }

    private static bool IsValidThousandsGrouped(ReadOnlySpan<char> value, char separator, bool requireShortFirstGroup)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        int firstSep = value.IndexOf(separator);
        if (firstSep < 0)
        {
            return (!requireShortFirstGroup || value.Length <= 3) && AllAsciiDigits(value);
        }

        ReadOnlySpan<char> firstGroup = value[..firstSep];
        if (firstGroup.IsEmpty || (requireShortFirstGroup && firstGroup.Length > 3) || !AllAsciiDigits(firstGroup))
        {
            return false;
        }

        ReadOnlySpan<char> rest = value[(firstSep + 1)..];
        while (true)
        {
            int nextSep = rest.IndexOf(separator);
            ReadOnlySpan<char> group = nextSep < 0 ? rest : rest[..nextSep];
            if (group.Length != 3 || !AllAsciiDigits(group))
            {
                return false;
            }

            if (nextSep < 0)
            {
                return true;
            }

            rest = rest[(nextSep + 1)..];
        }
    }

    private static bool AllAsciiDigits(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (!char.IsAsciiDigit(span[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string ReadDigitsFromTemplatesCore(
        Mat image,
        IReadOnlyList<GlyphTemplate> templates,
        double minScore,
        bool isBinaryMask)
    {
        ArgumentNullException.ThrowIfNull(image);

        if (image.Empty() || templates.Count == 0)
        {
            return string.Empty;
        }

        List<NormalizedGlyph> normalizedTemplates = new(templates.Count);
        foreach (GlyphTemplate tmpl in templates)
        {
            if (tmpl.Mask is null || tmpl.Mask.Empty())
            {
                continue;
            }

            using Mat stripped = StripPadding(tmpl.Mask);
            if (stripped.Empty())
            {
                continue;
            }

            normalizedTemplates.Add(BuildNormalizedGlyph(tmpl.Character, stripped));
        }

        if (normalizedTemplates.Count == 0)
        {
            return string.Empty;
        }

        using Mat mask = BuildTextMask(image, isBinaryMask);
        List<(int X, Mat CharMask)> pieces = SegmentCharacters(mask);
        try
        {
            List<(int X, Mat CharMask)> split = SplitJoinedPieces(pieces);
            try
            {
                var sb = new StringBuilder(split.Count);
                foreach ((_, Mat charMask) in split)
                {
                    using Mat stripped = StripPadding(charMask);
                    if (stripped.Empty())
                    {
                        continue;
                    }

                    NormalizedGlyph probe = BuildNormalizedGlyph('?', stripped);
                    (char bestChar, double bestScore) = ClassifyGlyph(probe, normalizedTemplates);
                    if (bestScore >= minScore)
                    {
                        sb.Append(bestChar);
                    }
                }

                return sb.ToString();
            }
            finally
            {
                foreach ((_, Mat m) in split)
                {
                    m.Dispose();
                }
            }
        }
        finally
        {
            foreach ((_, Mat m) in pieces)
            {
                m.Dispose();
            }
        }
    }

    private static Mat BuildTextMask(Mat image, bool isBinaryMask)
    {
        if (isBinaryMask || image.Channels() == 1)
        {
            using Mat gray = ToGrayscale(image);
            var binary = new Mat();
            Cv2.Threshold(gray, binary, 127, 255, ThresholdTypes.Binary);
            return binary;
        }

        using Mat bgr = image.Channels() == 4 ? ConvertBgraToBgr(image) : image.Clone();
        using Mat hsv = new();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);

        // Bright, unsaturated mask matching farmbot/text.py TextStyle defaults.
        var mask = new Mat();
        Cv2.InRange(
            hsv,
            new Scalar(0, 0, DefaultMinValue),
            new Scalar(180, DefaultMaxSaturation, 255),
            mask);
        return mask;
    }

    private static Mat ConvertBgraToBgr(Mat bgra)
    {
        var bgr = new Mat();
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
        return bgr;
    }

    private static Mat ToGrayscale(Mat input)
    {
        if (input.Channels() == 1)
        {
            return input.Clone();
        }

        var gray = new Mat();
        if (input.Channels() == 3)
        {
            Cv2.CvtColor(input, gray, ColorConversionCodes.BGR2GRAY);
        }
        else if (input.Channels() == 4)
        {
            Cv2.CvtColor(input, gray, ColorConversionCodes.BGRA2GRAY);
        }
        else
        {
            throw new ArgumentException($"Unsupported channel count: {input.Channels()}.", nameof(input));
        }

        return gray;
    }

    private static List<(int X, Mat CharMask)> SegmentCharacters(Mat binaryMask)
    {
        using Mat labels = new();
        using Mat stats = new();
        using Mat centroids = new();
        int count = Cv2.ConnectedComponentsWithStats(binaryMask, labels, stats, centroids);

        List<int> parts = [];
        for (int i = 1; i < count; i++)
        {
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (area >= DefaultMinArea)
            {
                parts.Add(i);
            }
        }

        if (parts.Count == 0)
        {
            return [];
        }

        int[] heights = parts.Select(i => stats.At<int>(i, (int)ConnectedComponentsTypes.Height)).ToArray();
        int[] standing = heights.Where(h => h < binaryMask.Rows).ToArray();
        if (standing.Length == 0)
        {
            standing = heights;
        }

        int maxStanding = standing.Max();
        double usual = Median(standing.Where(h => h >= 0.5 * maxStanding).Select(h => (double)h).ToArray());
        int tallest = heights.Where(h => h <= DefaultTallerShare * usual).DefaultIfEmpty(heights.Max()).Max();

        List<int> heightFiltered = [];
        for (int idx = 0; idx < parts.Count; idx++)
        {
            int h = heights[idx];
            if (h >= DefaultMinHeightRatio * tallest && h <= tallest)
            {
                heightFiltered.Add(parts[idx]);
            }
        }

        if (heightFiltered.Count == 0)
        {
            return [];
        }

        double[] bottoms = heightFiltered
            .Select(i => (double)(stats.At<int>(i, (int)ConnectedComponentsTypes.Top) + stats.At<int>(i, (int)ConnectedComponentsTypes.Height)))
            .ToArray();
        double baseline = Median(bottoms);

        List<int> aligned = [];
        for (int idx = 0; idx < heightFiltered.Count; idx++)
        {
            if (Math.Abs(bottoms[idx] - baseline) <= DefaultBaselineShare * tallest)
            {
                aligned.Add(heightFiltered[idx]);
            }
        }

        aligned.Sort((a, b) =>
            stats.At<int>(a, (int)ConnectedComponentsTypes.Left)
                .CompareTo(stats.At<int>(b, (int)ConnectedComponentsTypes.Left)));

        int labelCols = labels.Cols;
        int[] labelData = ReadInts(labels);
        List<(int X, Mat CharMask)> chars = new(aligned.Count);
        foreach (int compId in aligned)
        {
            int x = stats.At<int>(compId, (int)ConnectedComponentsTypes.Left);
            int y = stats.At<int>(compId, (int)ConnectedComponentsTypes.Top);
            int w = stats.At<int>(compId, (int)ConnectedComponentsTypes.Width);
            int h = stats.At<int>(compId, (int)ConnectedComponentsTypes.Height);

            byte[] maskBytes = new byte[h * w];
            for (int r = 0; r < h; r++)
            {
                int srcRow = (y + r) * labelCols + x;
                int dstRow = r * w;
                for (int c = 0; c < w; c++)
                {
                    if (labelData[srcRow + c] == compId)
                    {
                        maskBytes[dstRow + c] = 255;
                    }
                }
            }

            var charMask = new Mat(h, w, MatType.CV_8UC1);
            Marshal.Copy(maskBytes, 0, charMask.Data, maskBytes.Length);
            chars.Add((x, charMask));
        }

        return chars;
    }

    private static List<(int X, Mat CharMask)> SplitJoinedPieces(List<(int X, Mat CharMask)> pieces)
    {
        List<(int X, Mat CharMask)> output = [];
        foreach ((int x, Mat mask) in pieces)
        {
            int h = mask.Rows;
            int w = mask.Cols;
            if (w <= DefaultJoinedWidthRatio * h)
            {
                output.Add((x, mask.Clone()));
                continue;
            }

            int n = Math.Min(w, Math.Max(2, (int)Math.Round(w / (DefaultDigitWidthRatio * h))));
            int[] columns = new int[w];
            byte[] maskBytes = ReadBytes(mask);
            for (int c = 0; c < w; c++)
            {
                int sum = 0;
                for (int r = 0; r < h; r++)
                {
                    if (maskBytes[(r * w) + c] > 0) sum++;
                }

                columns[c] = sum;
            }

            List<int> cuts = [0];
            int reach = Math.Max(1, (int)(w / (double)n * 0.3));
            for (int k = 1; k < n; k++)
            {
                if (cuts[^1] >= w - 1)
                {
                    break;
                }

                int guess = (int)Math.Round(k * w / (double)n);
                int lo = Math.Max(guess - reach, cuts[^1] + 1);
                int hi = Math.Min(guess + reach, w - 1);
                if (hi >= lo)
                {
                    int bestCol = lo;
                    int minSum = columns[lo];
                    for (int c = lo + 1; c <= hi; c++)
                    {
                        if (columns[c] < minSum)
                        {
                            minSum = columns[c];
                            bestCol = c;
                        }
                    }

                    cuts.Add(bestCol);
                }
                else
                {
                    cuts.Add(Math.Clamp(guess, cuts[^1] + 1, w - 1));
                }
            }

            cuts.Add(w);
            for (int i = 0; i < cuts.Count - 1; i++)
            {
                int a = cuts[i];
                int b = cuts[i + 1];
                if (b <= a)
                {
                    continue;
                }

                using Mat slice = new(mask, new Rect(a, 0, b - a, h));
                Mat trimmed = StripPadding(slice, threshold: 0);
                if (!trimmed.Empty())
                {
                    output.Add((x + a, trimmed));
                }
                else
                {
                    trimmed.Dispose();
                }
            }
        }

        return output;
    }

    private static NormalizedGlyph BuildNormalizedGlyph(char character, Mat mask)
    {
        double aspect = (double)mask.Cols / mask.Rows;
        int holes = CountHoles(mask);

        using var resized = new Mat();
        Cv2.Resize(mask, resized, new Size(GlyphBoxWidth, GlyphBoxHeight), 0, 0, InterpolationFlags.Area);

        bool[] bits = new bool[GlyphBoxWidth * GlyphBoxHeight];
        byte[] resizedBytes = ReadBytes(resized);
        for (int i = 0; i < bits.Length; i++)
        {
            bits[i] = resizedBytes[i] >= 128;
        }

        return new NormalizedGlyph(character, bits, aspect, holes);
    }

    private static (char Character, double Score) ClassifyGlyph(NormalizedGlyph probe, IReadOnlyList<NormalizedGlyph> templates)
    {
        char bestChar = '?';
        double bestScore = -1.0;

        foreach (NormalizedGlyph tmpl in templates)
        {
            int intersection = 0;
            int union = 0;
            for (int i = 0; i < probe.Bits.Length; i++)
            {
                bool p = probe.Bits[i];
                bool t = tmpl.Bits[i];
                if (p & t) intersection++;
                if (p | t) union++;
            }

            double iou = union > 0 ? (double)intersection / union : 0.0;
            double aspectPenalty = Math.Max(0.0, Math.Abs(probe.Aspect - tmpl.Aspect) - 0.15);
            double holePenalty = 0.3 * Math.Abs(probe.Holes - tmpl.Holes);
            double score = iou - aspectPenalty - holePenalty;

            if (score > bestScore)
            {
                bestScore = score;
                bestChar = tmpl.Character;
            }
        }

        return (bestChar, bestScore);
    }

    private static int CountHoles(Mat mask)
    {
        using var binary = new Mat();
        Cv2.Threshold(mask, binary, 0, 255, ThresholdTypes.Binary);

        using var padded = new Mat();
        Cv2.CopyMakeBorder(binary, padded, 1, 1, 1, 1, BorderTypes.Constant, Scalar.All(0));

        Cv2.FindContours(padded, out _, out HierarchyIndex[] hierarchy, RetrievalModes.CComp, ContourApproximationModes.ApproxSimple);
        if (hierarchy.Length == 0)
        {
            return 0;
        }

        int holes = 0;
        for (int i = 0; i < hierarchy.Length; i++)
        {
            if (hierarchy[i].Parent >= 0)
            {
                holes++;
            }
        }

        return holes;
    }

    private static byte[] ReadBytes(Mat mat)
    {
        int total = mat.Rows * mat.Cols * mat.Channels();
        byte[] buffer = new byte[total];
        if (mat.IsContinuous())
        {
            Marshal.Copy(mat.Data, buffer, 0, total);
        }
        else
        {
            using Mat contiguous = mat.Clone();
            Marshal.Copy(contiguous.Data, buffer, 0, total);
        }

        return buffer;
    }

    private static int[] ReadInts(Mat mat)
    {
        int total = mat.Rows * mat.Cols * mat.Channels();
        int[] buffer = new int[total];
        if (mat.IsContinuous())
        {
            Marshal.Copy(mat.Data, buffer, 0, total);
        }
        else
        {
            using Mat contiguous = mat.Clone();
            Marshal.Copy(contiguous.Data, buffer, 0, total);
        }

        return buffer;
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0)
        {
            return 0.0;
        }

        Array.Sort(values);
        int mid = values.Length / 2;
        return values.Length % 2 == 1
            ? values[mid]
            : (values[mid - 1] + values[mid]) * 0.5;
    }

    private readonly record struct NormalizedGlyph(char Character, bool[] Bits, double Aspect, int Holes);
}
