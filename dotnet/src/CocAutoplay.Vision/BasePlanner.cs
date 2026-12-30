namespace CocAutoplay.Vision;

/// <summary>
/// Pure deterministic summarizer and attack entry corner planner over detected village defenses.
/// </summary>
public static class BasePlanner
{
    private static readonly (string Name, float X, float Y)[] Corners =
    [
        ("nw", 0.15f, 0.15f),
        ("ne", 0.85f, 0.15f),
        ("sw", 0.15f, 0.85f),
        ("se", 0.85f, 0.85f),
    ];

    private static readonly Dictionary<string, double> ThreatWeights = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eagle"] = 5.0,
        ["monolith"] = 4.9,
        ["townhall"] = 4.7,
        ["th13"] = 4.5,
        ["firespitter"] = 4.4,
        ["inferno"] = 4.2,
        ["scattershot"] = 4.2,
        ["ad"] = 3.8,
        ["airsweeper"] = 3.6,
        ["spell_tower"] = 3.4,
        ["xbow"] = 2.4,
        ["clancastle"] = 2.2,
        ["giga_bomb"] = 2.2,
        ["wizztower"] = 1.6,
        ["bombtower"] = 1.2,
        ["archertower"] = 1.0,
        ["mortar"] = 0.9,
        ["cannon"] = 0.7,
        ["canon"] = 0.7,
        ["heropad"] = 0.6,
    };

    /// <summary>
    /// Summarizes detections into key defense/resource building counts.
    /// </summary>
    public static BaseScanSummary Summarize(IReadOnlyList<Detection> detections, int? townHallLevel = null)
    {
        ArgumentNullException.ThrowIfNull(detections);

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

        foreach (Detection det in detections)
        {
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
            TotalDetections: detections.Count,
            CountsByLabel: counts,
            TownHallCenter: thCenter);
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

        BaseScanSummary summary = Summarize(detections, townHallLevel);
        var scores = new Dictionary<string, double>(4, StringComparer.OrdinalIgnoreCase);

        foreach ((string cornerName, float cornerX, float cornerY) in Corners)
        {
            double threat = 0.0;

            foreach (Detection det in detections)
            {
                string label = CanonicalLabel(det.Label);
                if (!ThreatWeights.TryGetValue(label, out double weight))
                {
                    continue;
                }

                double nx = Math.Clamp(det.CenterX / imageWidth, 0.0, 1.0);
                double ny = Math.Clamp(det.CenterY / imageHeight, 0.0, 1.0);
                double dx = nx - cornerX;
                double dy = ny - cornerY;
                double dist = Math.Sqrt((dx * dx) + (dy * dy));
                double proximity = 1.0 / (dist + 0.25);
                double confidence = Math.Clamp(det.Confidence, 0.25f, 1.0f);

                threat += weight * confidence * proximity;

                if (label == "airsweeper")
                {
                    // Extra caution for approaching close to a sweeper when facing angle is unknown.
                    threat += 2.5 * confidence * proximity;
                }
            }

            if (sweeperArcs is not null)
            {
                foreach (SweeperArc arc in sweeperArcs)
                {
                    double sx = Math.Clamp(arc.CenterX / imageWidth, 0.0, 1.0);
                    double sy = Math.Clamp(arc.CenterY / imageHeight, 0.0, 1.0);
                    double toCornerX = cornerX - sx;
                    double toCornerY = cornerY - sy;
                    double length = Math.Sqrt((toCornerX * toCornerX) + (toCornerY * toCornerY));
                    if (length < 1e-6)
                    {
                        threat += 8.0;
                        continue;
                    }

                    double rad = arc.FacingAngleDegrees * Math.PI / 180.0;
                    double dirX = Math.Cos(rad);
                    double dirY = Math.Sin(rad);
                    double dot = ((toCornerX / length) * dirX) + ((toCornerY / length) * dirY);
                    double cosHalf = Math.Cos(Math.Clamp(arc.HalfAngleDegrees, 5f, 175f) * Math.PI / 180.0);

                    if (dot >= cosHalf)
                    {
                        threat += 8.0 * dot;
                    }
                }
            }

            scores[cornerName] = Math.Round(threat, 4);
        }

        // Deterministic tie-breaker follows Corners order: nw, ne, sw, se.
        (string bestName, float bestX, float bestY) = Corners[0];
        double bestScore = scores[bestName];
        double maxScore = bestScore;

        for (int i = 1; i < Corners.Length; i++)
        {
            (string name, float x, float y) = Corners[i];
            double score = scores[name];
            if (score < bestScore)
            {
                bestScore = score;
                bestName = name;
                bestX = x;
                bestY = y;
            }

            if (score > maxScore)
            {
                maxScore = score;
            }
        }

        string rationale = detections.Count == 0 && (sweeperArcs is null || sweeperArcs.Count == 0)
            ? $"Selected '{bestName}' (default corner: no defenses detected)."
            : $"Selected '{bestName}' (threat {bestScore:F2} vs max {maxScore:F2}): lowest core and Air Sweeper exposure.";

        return new AttackPlan(bestName, bestX, bestY, scores, rationale, summary);
    }

    private static string CanonicalLabel(string rawLabel) =>
        rawLabel.Trim().ToLowerInvariant() switch
        {
            "th13" or "town hall" or "townhall" => "townhall",
            "air defense" or "ad" => "ad",
            "air sweeper" or "airsweeper" => "airsweeper",
            "inferno tower" or "inferno" => "inferno",
            "eagle artillery" or "eagle" => "eagle",
            "x-bow" or "xbow" => "xbow",
            "gold mine" or "elixir collector" or "dark elixir drill" or "collector" => "collector",
            "spell tower" or "spell_tower" => "spell_tower",
            var other => other,
        };
}
