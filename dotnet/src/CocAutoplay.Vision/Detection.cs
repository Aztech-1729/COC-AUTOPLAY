namespace CocAutoplay.Vision;

/// <summary>
/// Axis-aligned bounding box in pixel coordinates (<c>X1, Y1, X2, Y2</c>).
/// </summary>
public readonly record struct BoundingBox(float X1, float Y1, float X2, float Y2)
{
    public float Width => MathF.Max(0f, X2 - X1);
    public float Height => MathF.Max(0f, Y2 - Y1);
    public float Area => Width * Height;
    public float CenterX => (X1 + X2) * 0.5f;
    public float CenterY => (Y1 + Y2) * 0.5f;
    public bool IsValid =>
        float.IsFinite(X1) && float.IsFinite(Y1) &&
        float.IsFinite(X2) && float.IsFinite(Y2) &&
        X2 > X1 && Y2 > Y1;

    /// <summary>
    /// Creates a box from center coordinates and width/height.
    /// </summary>
    public static BoundingBox FromCenterSize(float cx, float cy, float width, float height)
    {
        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        return new BoundingBox(cx - halfW, cy - halfH, cx + halfW, cy + halfH);
    }

    /// <summary>
    /// Clamps box coordinates into <c>[0, maxWidth] x [0, maxHeight]</c>.
    /// </summary>
    public BoundingBox Clamp(float maxWidth, float maxHeight) =>
        new(
            Math.Clamp(X1, 0f, maxWidth),
            Math.Clamp(Y1, 0f, maxHeight),
            Math.Clamp(X2, 0f, maxWidth),
            Math.Clamp(Y2, 0f, maxHeight));

    /// <summary>
    /// Computes Intersection over Union (IoU) with <paramref name="other"/>.
    /// </summary>
    public float IoU(BoundingBox other)
    {
        float interLeft = MathF.Max(X1, other.X1);
        float interTop = MathF.Max(Y1, other.Y1);
        float interRight = MathF.Min(X2, other.X2);
        float interBottom = MathF.Min(Y2, other.Y2);

        float interW = MathF.Max(0f, interRight - interLeft);
        float interH = MathF.Max(0f, interBottom - interTop);
        float interArea = interW * interH;
        if (interArea <= 0f)
        {
            return 0f;
        }

        float union = Area + other.Area - interArea;
        return union <= 0f ? 0f : interArea / union;
    }
}

/// <summary>
/// A single detected building or defense on a Clash of Clans village frame.
/// </summary>
public sealed record Detection(
    int ClassId,
    string ClassName,
    string Label,
    float Confidence,
    BoundingBox Box,
    int? Level = null)
{
    public float CenterX => Box.CenterX;
    public float CenterY => Box.CenterY;
}

/// <summary>
/// Aggregated building/defense counts extracted from a base scan.
/// </summary>
public sealed record BaseScanSummary(
    int TownHallCount,
    int? TownHallLevel,
    int AirDefenseCount,
    int AirSweeperCount,
    int InfernoCount,
    int EagleCount,
    int ScattershotCount,
    int XBowCount,
    int CollectorCount,
    int MonolithCount,
    int FirespitterCount,
    int TotalDetections,
    IReadOnlyDictionary<string, int> CountsByLabel,
    (float X, float Y)? TownHallCenter = null);

/// <summary>
/// Optional directional metadata for an Air Sweeper cone when facing angle is known.
/// </summary>
public sealed record SweeperArc(float CenterX, float CenterY, float FacingAngleDegrees, float HalfAngleDegrees = 60f);

/// <summary>
/// Deterministic attack entry recommendation computed from detected defenses.
/// </summary>
public sealed record AttackPlan(
    string EntryCorner,
    float EntryNormalizedX,
    float EntryNormalizedY,
    IReadOnlyDictionary<string, double> CornerThreatScores,
    string Rationale,
    BaseScanSummary Summary);

/// <summary>
/// Transform metadata returned by letterbox preprocessing so model boxes can be mapped back to source pixels.
/// </summary>
public sealed record LetterboxInfo(
    int InputWidth,
    int InputHeight,
    int SourceWidth,
    int SourceHeight,
    float Scale,
    float PadX,
    float PadY);

/// <summary>
/// Typed representation of <c>farmbot/assets/vision52.json</c>.
/// </summary>
public sealed record VisionConfig(
    IReadOnlyList<string> Classes,
    float LiveThreshold,
    float ScoutThreshold,
    IReadOnlyList<string> DetailLabels,
    float DetailThreshold,
    IReadOnlyDictionary<string, string> ExpectedSha256);
