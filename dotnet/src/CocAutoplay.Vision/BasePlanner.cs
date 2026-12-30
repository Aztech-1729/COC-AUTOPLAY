namespace CocAutoplay.Vision;

/// <summary>
/// Pure deterministic summarizer and attack entry corner planner over detected village defenses.
/// </summary>
public static class BasePlanner
{
    private const double SweeperExtraCautionWeight = 2.5;

    private const double CornerLow = 0.15f;
    private const double CornerHigh = 0.85f;

    private static readonly (string Name, float X, float Y)[] Corners =
    [
        ("nw", 0.15f, 0.15f),
        ("ne", 0.85f, 0.15f),
        ("sw", 0.15f, 0.85f),
        ("se", 0.85f, 0.85f),
    ];

    private static readonly double CenterToCornerProximity =
        1.0 / (Math.Sqrt((0.35 * 0.35) + (0.35 * 0.35)) + 0.25);

    /// <summary>
    /// Summarizes detections into key defense/resource building counts.
    /// </summary>
    public static BaseScanSummary Summarize(IReadOnlyList<Detection> detections, int? townHallLevel = null)
    {
        ArgumentNullException.ThrowIfNull(detections);
        return SummarizeAndScore(detections, imageWidth: 0, imageHeight: 0, townHallLevel, sweeperArcs: null, scoreCorners: false, out _, out _, out _, out _);
    }

    /// <summary>
    /// Selects the lowest-threat entry corner (<c>nw</c>, <c>ne</c>, <c>sw</c>, or <c>se</c>)
    /// avoiding heavy core defenses and Air Sweeper proximity/facing arcs.
    /// </summary>
    public static AttackPlan PlanAttack(
        IReadOnlyList<Detection> detections,
        int imageWidth,
        int imageHeight,
        int? townHallLevel = null,
        IReadOnlyList<SweeperArc>? sweeperArcs = null)
    {
        ArgumentNullException.ThrowIfNull(detections);
        ArgumentOutOfRangeException.ThrowIfLessThan(imageWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(imageHeight, 1);

        BaseScanSummary summary = SummarizeAndScore(
            detections,
            imageWidth,
            imageHeight,
            townHallLevel,
            sweeperArcs,
            scoreCorners: true,
            out double threatNw,
            out double threatNe,
            out double threatSw,
            out double threatSe);

        double s0 = Math.Round(threatNw, 4);
        double s1 = Math.Round(threatNe, 4);
        double s2 = Math.Round(threatSw, 4);
        double s3 = Math.Round(threatSe, 4);

        var scores = new Dictionary<string, double>(4, StringComparer.OrdinalIgnoreCase)
        {
            ["nw"] = s0,
            ["ne"] = s1,
            ["sw"] = s2,
            ["se"] = s3,
        };

        // Deterministic tie-breaker follows Corners order: nw, ne, sw, se.
        int bestIdx = 0;
        double bestScore = s0;
        double maxScore = s0;

        if (s1 < bestScore) { bestScore = s1; bestIdx = 1; }
        if (s1 > maxScore) maxScore = s1;

        if (s2 < bestScore) { bestScore = s2; bestIdx = 2; }
        if (s2 > maxScore) maxScore = s2;

        if (s3 < bestScore) { bestScore = s3; bestIdx = 3; }
        if (s3 > maxScore) maxScore = s3;

        (string bestName, float bestX, float bestY) = Corners[bestIdx];
        string rationale = detections.Count == 0 && (sweeperArcs is null || sweeperArcs.Count == 0)
            ? $"Selected '{bestName}' (default corner: no defenses detected)."
            : $"Selected '{bestName}' (threat {bestScore:F2} vs max {maxScore:F2}): lowest core and Air Sweeper exposure.";

        return new AttackPlan(bestName, bestX, bestY, scores, rationale, summary);
    }

    /// <summary>
    /// Estimates baseline, resolution-independent threat for one of the four entry corners
    /// (<c>nw</c>, <c>ne</c>, <c>sw</c>, or <c>se</c>) from aggregate <see cref="BaseScanSummary"/> counts
    /// assuming unit confidence and center-weighted proximity. Use <see cref="PlanAttack"/> when defense
    /// coordinates or Air Sweeper facing arcs are available.
    /// </summary>
    public static double EstimateCornerThreat(BaseScanSummary summary, string corner)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentException.ThrowIfNullOrWhiteSpace(corner);

        ReadOnlySpan<char> c = corner.AsSpan().Trim();
        if (!c.Equals("nw", StringComparison.OrdinalIgnoreCase) &&
            !c.Equals("ne", StringComparison.OrdinalIgnoreCase) &&
            !c.Equals("sw", StringComparison.OrdinalIgnoreCase) &&
            !c.Equals("se", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Corner must be one of 'nw', 'ne', 'sw', or 'se' (got '{corner}').", nameof(corner));
        }

        double weightedTotal =
            (Math.Max(0, summary.EagleCount) * 5.0) +
            (Math.Max(0, summary.MonolithCount) * 4.9) +
            (Math.Max(0, summary.TownHallCount) * 4.7) +
            (Math.Max(0, summary.FirespitterCount) * 4.4) +
            (Math.Max(0, summary.InfernoCount) * 4.2) +
            (Math.Max(0, summary.ScattershotCount) * 4.2) +
            (Math.Max(0, summary.AirDefenseCount) * 3.8) +
            (Math.Max(0, summary.AirSweeperCount) * (3.6 + SweeperExtraCautionWeight)) +
            (Math.Max(0, summary.XBowCount) * 2.4);

        if (summary.CountsByLabel is not null)
        {
            foreach (KeyValuePair<string, int> entry in summary.CountsByLabel)
            {
                if (entry.Value <= 0 || string.IsNullOrEmpty(entry.Key))
                {
                    continue;
                }

                string canonical = CanonicalLabel(entry.Key);
                if (IsCoreSummaryDefense(canonical))
                {
                    continue;
                }

                if (TryGetThreatWeight(canonical, out double weight))
                {
                    weightedTotal += weight * entry.Value;
                }
            }
        }

        return Math.Round(weightedTotal * CenterToCornerProximity, 4);
    }

    private static BaseScanSummary SummarizeAndScore(
        IReadOnlyList<Detection> detections,
        int imageWidth,
        int imageHeight,
        int? townHallLevel,
        IReadOnlyList<SweeperArc>? sweeperArcs,
        bool scoreCorners,
        out double threatNw,
        out double threatNe,
        out double threatSw,
        out double threatSe)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int townHallCount = 0;
        int? resolvedThLevel = townHallLevel;
        float bestThConfidence = -1f;
        (float X, float Y)? thCenter = null;

        int airDefenseCount = 0;
        int airSweeperCount = 0;
        int infernoCount = 0;
        int eagleCount = 0;
        int scattershotCount = 0;
        int xBowCount = 0;
        int collectorCount = 0;
        int monolithCount = 0;
        int firespitterCount = 0;

        threatNw = 0.0;
        threatNe = 0.0;
        threatSw = 0.0;
        threatSe = 0.0;

        int count = detections.Count;
        for (int i = 0; i < count; i++)
        {
            Detection det = detections[i];
            string label = CanonicalLabel(det.Label);
            counts[label] = counts.TryGetValue(label, out int existing) ? existing + 1 : 1;

            switch (label)
            {
                case "townhall":
                    townHallCount++;
                    if (det.Confidence > bestThConfidence)
                    {
                        bestThConfidence = det.Confidence;
                        thCenter = (det.CenterX, det.CenterY);
                        if (resolvedThLevel is null && det.Level is not null)
                        {
                            resolvedThLevel = det.Level;
                        }
                    }
                    break;
                case "ad":
                    airDefenseCount++;
                    break;
                case "airsweeper":
                    airSweeperCount++;
                    break;
                case "inferno":
                    infernoCount++;
                    break;
                case "eagle":
                    eagleCount++;
                    break;
                case "scattershot":
                    scattershotCount++;
                    break;
                case "xbow":
                    xBowCount++;
                    break;
                case "collector":
                    collectorCount++;
                    break;
                case "monolith":
                    monolithCount++;
                    break;
                case "firespitter":
                    firespitterCount++;
                    break;
            }

            if (scoreCorners && TryGetThreatWeight(label, out double weight))
            {
                double nx = Math.Clamp(det.CenterX / imageWidth, 0.0, 1.0);
                double ny = Math.Clamp(det.CenterY / imageHeight, 0.0, 1.0);
                double confidence = Math.Clamp(det.Confidence, 0.25f, 1.0f);
                double effectiveWeight = label == "airsweeper"
                    ? (weight + SweeperExtraCautionWeight) * confidence
                    : weight * confidence;

                double dxW = nx - CornerLow;
                double dxE = nx - CornerHigh;
                double dyN = ny - CornerLow;
                double dyS = ny - CornerHigh;

                double dxW2 = dxW * dxW;
                double dxE2 = dxE * dxE;
                double dyN2 = dyN * dyN;
                double dyS2 = dyS * dyS;

                threatNw += effectiveWeight / (Math.Sqrt(dxW2 + dyN2) + 0.25);
                threatNe += effectiveWeight / (Math.Sqrt(dxE2 + dyN2) + 0.25);
                threatSw += effectiveWeight / (Math.Sqrt(dxW2 + dyS2) + 0.25);
                threatSe += effectiveWeight / (Math.Sqrt(dxE2 + dyS2) + 0.25);
            }
        }

        if (scoreCorners && sweeperArcs is not null)
        {
            int arcCount = sweeperArcs.Count;
            for (int i = 0; i < arcCount; i++)
            {
                SweeperArc arc = sweeperArcs[i];
                double sx = Math.Clamp(arc.CenterX / imageWidth, 0.0, 1.0);
                double sy = Math.Clamp(arc.CenterY / imageHeight, 0.0, 1.0);
                double rad = arc.FacingAngleDegrees * Math.PI / 180.0;
                double dirX = Math.Cos(rad);
                double dirY = Math.Sin(rad);
                double cosHalf = Math.Cos(Math.Clamp(arc.HalfAngleDegrees, 5f, 175f) * Math.PI / 180.0);

                threatNw += ScoreSweeperArc(CornerLow - sx, CornerLow - sy, dirX, dirY, cosHalf);
                threatNe += ScoreSweeperArc(CornerHigh - sx, CornerLow - sy, dirX, dirY, cosHalf);
                threatSw += ScoreSweeperArc(CornerLow - sx, CornerHigh - sy, dirX, dirY, cosHalf);
                threatSe += ScoreSweeperArc(CornerHigh - sx, CornerHigh - sy, dirX, dirY, cosHalf);
            }
        }

        return new BaseScanSummary(
            TownHallCount: townHallCount,
            TownHallLevel: resolvedThLevel,
            AirDefenseCount: airDefenseCount,
            AirSweeperCount: airSweeperCount,
            InfernoCount: infernoCount,
            EagleCount: eagleCount,
            ScattershotCount: scattershotCount,
            XBowCount: xBowCount,
            CollectorCount: collectorCount,
            MonolithCount: monolithCount,
            FirespitterCount: firespitterCount,
            TotalDetections: count,
            CountsByLabel: counts,
            TownHallCenter: thCenter);
    }

    private static double ScoreSweeperArc(double toCornerX, double toCornerY, double dirX, double dirY, double cosHalf)
    {
        double length = Math.Sqrt((toCornerX * toCornerX) + (toCornerY * toCornerY));
        if (length < 1e-6)
        {
            return 8.0;
        }

        double dot = ((toCornerX / length) * dirX) + ((toCornerY / length) * dirY);
        return dot >= cosHalf ? 8.0 * dot : 0.0;
    }

    private static bool IsCoreSummaryDefense(string canonical) => canonical is
        "eagle" or "monolith" or "townhall" or "firespitter" or
        "inferno" or "scattershot" or "ad" or "airsweeper" or "xbow";

    private static bool TryGetThreatWeight(string canonical, out double weight)
    {
        weight = canonical switch
        {
            "eagle" => 5.0,
            "monolith" => 4.9,
            "townhall" => 4.7,
            "th13" => 4.5,
            "firespitter" => 4.4,
            "inferno" => 4.2,
            "scattershot" => 4.2,
            "ad" => 3.8,
            "airsweeper" => 3.6,
            "spell_tower" => 3.4,
            "xbow" => 2.4,
            "clancastle" => 2.2,
            "giga_bomb" => 2.2,
            "wizztower" => 1.6,
            "bombtower" => 1.2,
            "archertower" => 1.0,
            "mortar" => 0.9,
            "cannon" => 0.7,
            "canon" => 0.7,
            "heropad" => 0.6,
            _ => -1.0,
        };
        return weight >= 0.0;
    }

    private static string CanonicalLabel(string rawLabel)
    {
        ReadOnlySpan<char> trimmed = rawLabel.AsSpan().Trim();
        switch (trimmed.Length)
        {
            case 2:
                if (trimmed.Equals("ad", StringComparison.OrdinalIgnoreCase)) return "ad";
                break;
            case 4:
                if (trimmed.Equals("th13", StringComparison.OrdinalIgnoreCase)) return "townhall";
                if (trimmed.Equals("xbow", StringComparison.OrdinalIgnoreCase)) return "xbow";
                break;
            case 5:
                if (trimmed.Equals("eagle", StringComparison.OrdinalIgnoreCase)) return "eagle";
                if (trimmed.Equals("x-bow", StringComparison.OrdinalIgnoreCase)) return "xbow";
                if (trimmed.Equals("canon", StringComparison.OrdinalIgnoreCase)) return "canon";
                break;
            case 6:
                if (trimmed.Equals("cannon", StringComparison.OrdinalIgnoreCase)) return "cannon";
                if (trimmed.Equals("mortar", StringComparison.OrdinalIgnoreCase)) return "mortar";
                break;
            case 7:
                if (trimmed.Equals("inferno", StringComparison.OrdinalIgnoreCase)) return "inferno";
                if (trimmed.Equals("heropad", StringComparison.OrdinalIgnoreCase)) return "heropad";
                break;
            case 8:
                if (trimmed.Equals("townhall", StringComparison.OrdinalIgnoreCase)) return "townhall";
                if (trimmed.Equals("monolith", StringComparison.OrdinalIgnoreCase)) return "monolith";
                break;
            case 9:
                if (trimmed.Equals("town hall", StringComparison.OrdinalIgnoreCase)) return "townhall";
                if (trimmed.Equals("collector", StringComparison.OrdinalIgnoreCase)) return "collector";
                if (trimmed.Equals("gold mine", StringComparison.OrdinalIgnoreCase)) return "collector";
                if (trimmed.Equals("wizztower", StringComparison.OrdinalIgnoreCase)) return "wizztower";
                if (trimmed.Equals("bombtower", StringComparison.OrdinalIgnoreCase)) return "bombtower";
                if (trimmed.Equals("giga_bomb", StringComparison.OrdinalIgnoreCase)) return "giga_bomb";
                break;
            case 10:
                if (trimmed.Equals("airsweeper", StringComparison.OrdinalIgnoreCase)) return "airsweeper";
                if (trimmed.Equals("clancastle", StringComparison.OrdinalIgnoreCase)) return "clancastle";
                break;
            case 11:
                if (trimmed.Equals("air defense", StringComparison.OrdinalIgnoreCase)) return "ad";
                if (trimmed.Equals("air sweeper", StringComparison.OrdinalIgnoreCase)) return "airsweeper";
                if (trimmed.Equals("spell tower", StringComparison.OrdinalIgnoreCase)) return "spell_tower";
                if (trimmed.Equals("spell_tower", StringComparison.OrdinalIgnoreCase)) return "spell_tower";
                if (trimmed.Equals("firespitter", StringComparison.OrdinalIgnoreCase)) return "firespitter";
                if (trimmed.Equals("scattershot", StringComparison.OrdinalIgnoreCase)) return "scattershot";
                if (trimmed.Equals("archertower", StringComparison.OrdinalIgnoreCase)) return "archertower";
                break;
            case 13:
                if (trimmed.Equals("inferno tower", StringComparison.OrdinalIgnoreCase)) return "inferno";
                break;
            case 15:
                if (trimmed.Equals("eagle artillery", StringComparison.OrdinalIgnoreCase)) return "eagle";
                break;
            case 16:
                if (trimmed.Equals("elixir collector", StringComparison.OrdinalIgnoreCase)) return "collector";
                break;
            case 17:
                if (trimmed.Equals("dark elixir drill", StringComparison.OrdinalIgnoreCase)) return "collector";
                break;
        }

        return trimmed.ToString().ToLowerInvariant();
    }
}
