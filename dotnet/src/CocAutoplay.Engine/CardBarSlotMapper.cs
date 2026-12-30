using System.Buffers;
using System.Runtime.InteropServices;
using CocAutoplay.Vision;
using OpenCvSharp;

namespace CocAutoplay.Engine;

/// <summary>
/// Maps ONNX card detections, template matches, and canonical card-bar ROIs onto
/// normalized <see cref="BattleCardSlot"/> entries (<c>troop</c>, <c>hero</c>,
/// <c>siege</c>, <c>spell</c>, <c>cc</c>) without throwing when templates or ONNX
/// detectors are absent.
/// </summary>
public static class CardBarSlotMapper
{
    public const int CanonicalScreenHeight = 920;
    public const int CanonicalBarTopOffset = 160;
    public const int CanonicalBarHeight = 110;
    public const int DefaultFallbackTroopX = 110;
    public const int DefaultFallbackTroopY = 622;
    public const float DefaultMinOnnxConfidence = 0.25f;
    public const double DefaultTemplateThreshold = 0.78;

    private const int MinSlotSpacingX = 28;
    private const int MinSlotSpacingY = 28;

    /// <summary>
    /// Real <c>templates/cards/</c> folders and files present in the repository, paired with their
    /// default slot kind (<c>null</c> means per-file classification via <see cref="ClassifyCardKind"/>).
    /// </summary>
    private static readonly (string TemplatePath, string? ForcedKind)[] RealCardTemplateSources =
    [
        ("cards/heroes", "hero"),
        ("cards/archer_queen", "hero"),
        ("cards/grand_warden", "hero"),
        ("cards/royal_champion", "hero"),
        ("cards/air", "troop"),
        ("cards/ground", "troop"),
        ("cards/units", null),
        ("cards/units/lightning_spell", "spell"),
        ("cards/bat_spell", "spell"),
        ("cards/earthquake_spell", "spell"),
        ("cards/invisibility_spell", "spell"),
        ("cards/totem_spell", "spell"),
    ];

    /// <summary>
    /// Legacy synthetic template paths kept for backward compatibility with existing tests
    /// and custom template directories.
    /// </summary>
    private static readonly (string TemplatePath, string Kind)[] LegacyCardTemplateSources =
    [
        ("cards/troop", "troop"),
        ("cards/siege", "siege"),
        ("cards/hero", "hero"),
        ("cards/cc", "cc"),
        ("cards/spell", "spell"),
    ];

    private static readonly HashSet<string> NonCardOverlays = new(StringComparer.OrdinalIgnoreCase)
    {
        "rocket_spear",
        "giant_arrow",
        "warden_air",
        "warden_ground",
    };

    private static readonly HashSet<string> HeroNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "hero",
        "heroes",
        "single",
        "king",
        "barbarian_king",
        "queen",
        "archer_queen",
        "warden",
        "grand_warden",
        "champion",
        "royal_champion",
        "duke",
        "dragon_duke",
        "prince",
        "minion_prince",
    };

    private static readonly HashSet<string> SiegeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "siege",
        "siege_machine",
        "wall_wrecker",
        "battle_blimp",
        "stone_slammer",
        "siege_barracks",
        "log_launcher",
        "flame_flinger",
        "battle_drill",
        "troop_launcher",
        "sky_wagon",
    };

    private static readonly HashSet<string> ClanCastleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cc",
        "castle",
        "clan_castle",
        "clancastle",
        "cc_troops",
        "clan_castle_troops",
    };

    private static readonly HashSet<string> SpellNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "spell",
        "spells",
        "rage",
        "heal",
        "healing",
        "jump",
        "freeze",
        "clone",
        "invisibility",
        "recall",
        "revive",
        "lightning",
        "zap",
        "earthquake",
        "poison",
        "haste",
        "skeleton",
        "bat",
        "overgrowth",
        "totem",
        "ice_block",
        "angry",
        "heroic",
    };

    private static readonly HashSet<string> TroopNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "troop",
        "troops",
        "unit",
        "barbarian",
        "archer",
        "giant",
        "goblin",
        "wall_breaker",
        "balloon",
        "wizard",
        "healer",
        "dragon",
        "pekka",
        "baby_dragon",
        "miner",
        "electro_dragon",
        "yeti",
        "dragon_rider",
        "electro_titan",
        "root_rider",
        "thrower",
        "meteor_golem",
        "minion",
        "hog_rider",
        "valkyrie",
        "golem",
        "witch",
        "lava_hound",
        "bowler",
        "ice_golem",
        "headhunter",
        "apprentice_warden",
        "druid",
        "furnace",
        "ruin_witch",
        "barch_squad",
        "wall_breaker_squad",
        "balloon_squad",
        "baby_dragon_squad",
        "dragons_squad",
        "giant_wizard_squad",
        "golem_witch_squad",
        "healer_squad",
        "hog_rider_squad",
        "miner_squad",
        "minion_squad",
        "pekka_titan_squad",
    };

    private readonly record struct ScoredSlot(BattleCardSlot Slot, double Score);

    /// <summary>
    /// Computes the deployment card-bar region scaled from <c>farmbot/config.py</c>'s
    /// canonical <c>920px</c>-tall band (<c>[0, -160, 0, 110]</c>).
    /// When <paramref name="includeBottomMargin"/> is <c>true</c>, the ROI runs all the way
    /// to the bottom edge so cards near the frame edge are never clipped.
    /// </summary>
    public static Rect ComputeCardBarRoi(int screenWidth, int screenHeight, bool includeBottomMargin = true)
    {
        if (screenWidth <= 0 || screenHeight <= 0)
        {
            return new Rect(0, 0, 0, 0);
        }

        int topOffset = Math.Max(1, (int)Math.Round(screenHeight * (CanonicalBarTopOffset / (double)CanonicalScreenHeight)));
        int y = Math.Clamp(screenHeight - topOffset, 0, screenHeight);
        int remaining = screenHeight - y;
        if (remaining <= 0)
        {
            return new Rect(0, 0, 0, 0);
        }

        if (includeBottomMargin)
        {
            return new Rect(0, y, screenWidth, remaining);
        }

        int scaledHeight = Math.Max(1, (int)Math.Round(screenHeight * (CanonicalBarHeight / (double)CanonicalScreenHeight)));
        return new Rect(0, y, screenWidth, Math.Min(scaledHeight, remaining));
    }

    /// <summary>
    /// Computes a safe default fallback troop slot clamped inside the frame and card bar.
    /// Returns exact <c>(110, 622)</c> for canonical <c>860x672</c> screens (or non-positive dims).
    /// </summary>
    public static BattleCardSlot ComputeFallbackTroopSlot(
        int screenWidth = AttackTask.ScreenWidth,
        int screenHeight = AttackTask.ScreenHeight)
    {
        if (screenWidth <= 0 || screenHeight <= 0 ||
            (screenWidth == AttackTask.ScreenWidth && screenHeight == AttackTask.ScreenHeight))
        {
            return new BattleCardSlot("troop", DefaultFallbackTroopX, DefaultFallbackTroopY, 1, "default_troop");
        }

        Rect bar = ComputeCardBarRoi(screenWidth, screenHeight, includeBottomMargin: true);
        int x = Math.Clamp((int)Math.Round(screenWidth * (DefaultFallbackTroopX / (double)AttackTask.ScreenWidth)), 0, screenWidth - 1);
        int y = Math.Clamp(bar.Y + (bar.Height / 2), 0, screenHeight - 1);
        return new BattleCardSlot("troop", x, y, 1, "default_troop");
    }

    /// <summary>
    /// Classifies a template path, ONNX class name, or unit slug into one of the five
    /// battle slot kinds (<c>troop</c>, <c>hero</c>, <c>siege</c>, <c>spell</c>, <c>cc</c>),
    /// or returns <c>null</c> for non-card overlays and unrelated building classes.
    /// </summary>
    public static string? ClassifyCardKind(string? labelOrTemplateName)
    {
        string normalized = NormalizePath(labelOrTemplateName);
        if (normalized.Length == 0)
        {
            return null;
        }

        string leaf = StripVariantSuffix(ExtractSlotLabel(normalized));
        if (NonCardOverlays.Contains(leaf))
        {
            return null;
        }

        // Check explicit directory prefixes first.
        if (normalized.StartsWith("cards/heroes/", StringComparison.OrdinalIgnoreCase))
        {
            return "hero";
        }
        if (normalized.StartsWith("cards/siege/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "cards/siege", StringComparison.OrdinalIgnoreCase))
        {
            return "siege";
        }
        if (normalized.StartsWith("cards/cc/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "cards/cc", StringComparison.OrdinalIgnoreCase))
        {
            return "cc";
        }
        if (normalized.StartsWith("cards/spell/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "cards/spell", StringComparison.OrdinalIgnoreCase))
        {
            return "spell";
        }
        if (normalized.StartsWith("cards/hero/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "cards/hero", StringComparison.OrdinalIgnoreCase))
        {
            return "hero";
        }
        if (normalized.StartsWith("cards/air/", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("cards/ground/", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("cards/troop/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "cards/troop", StringComparison.OrdinalIgnoreCase))
        {
            return "troop";
        }

        // Exact unit / ONNX class slug lookup.
        if (ClanCastleNames.Contains(leaf))
        {
            return "cc";
        }
        if (SiegeNames.Contains(leaf))
        {
            return "siege";
        }
        if (HeroNames.Contains(leaf))
        {
            return "hero";
        }
        if (leaf.EndsWith("_spell", StringComparison.OrdinalIgnoreCase) || SpellNames.Contains(leaf))
        {
            return "spell";
        }
        if (TroopNames.Contains(leaf) ||
            leaf.StartsWith("super_", StringComparison.OrdinalIgnoreCase) ||
            leaf.EndsWith("_squad", StringComparison.OrdinalIgnoreCase))
        {
            return "troop";
        }

        return null;
    }

    /// <summary>
    /// Extracts a concise unit/slot label from a relative template path
    /// (e.g. <c>"cards/units/lightning_spell/2"</c> -&gt; <c>"lightning_spell"</c>).
    /// </summary>
    public static string ExtractSlotLabel(string? rawName)
    {
        string normalized = NormalizePath(rawName);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return string.Empty;
        }

        string last = parts[^1];
        if (parts.Length >= 2 && IsNumericVariant(last))
        {
            return parts[^2];
        }

        return last;
    }

    /// <summary>
    /// Maps ONNX <see cref="Detection"/> results inside the card-bar ROI into deduplicated,
    /// left-to-right ordered <see cref="BattleCardSlot"/> instances. Non-card classes
    /// (such as buildings from <c>v5_640.onnx</c>) and out-of-ROI hits are safely ignored.
    /// </summary>
    public static IReadOnlyList<BattleCardSlot> MapFromDetections(
        IReadOnlyList<Detection>? detections,
        int screenWidth,
        int screenHeight,
        float minConfidence = DefaultMinOnnxConfidence,
        Rect? cardBarRoi = null)
    {
        if (detections is null || detections.Count == 0 || screenWidth <= 0 || screenHeight <= 0)
        {
            return [];
        }

        Rect roi = ClampRoi(cardBarRoi ?? ComputeCardBarRoi(screenWidth, screenHeight), screenWidth, screenHeight);
        if (roi.Width <= 0 || roi.Height <= 0)
        {
            return [];
        }

        float cutoff = float.IsFinite(minConfidence) ? Math.Clamp(minConfidence, 0f, 1f) : DefaultMinOnnxConfidence;
        List<ScoredSlot> candidates = [];

        for (int i = 0; i < detections.Count; i++)
        {
            Detection det = detections[i];
            if (det is null || !float.IsFinite(det.Confidence) || det.Confidence < cutoff || !det.Box.IsValid)
            {
                continue;
            }

            string? kind = ClassifyCardKind(det.Label) ?? ClassifyCardKind(det.ClassName);
            if (kind is null)
            {
                continue;
            }

            float cx = det.CenterX;
            float cy = det.CenterY;
            if (!float.IsFinite(cx) || !float.IsFinite(cy) || !ContainsPoint(roi, cx, cy))
            {
                continue;
            }

            int x = Math.Clamp((int)MathF.Round(cx), 0, screenWidth - 1);
            int y = Math.Clamp((int)MathF.Round(cy), 0, screenHeight - 1);
            string rawLabel = !string.IsNullOrWhiteSpace(det.Label) ? det.Label : det.ClassName;
            string label = ExtractSlotLabel(rawLabel);

            candidates.Add(new ScoredSlot(new BattleCardSlot(kind, x, y, 1, label), det.Confidence));
        }

        return DeduplicateAndSort(candidates);
    }

    /// <summary>
    /// Maps <see cref="TemplateMatch"/> hits inside the card-bar ROI into deduplicated,
    /// left-to-right ordered <see cref="BattleCardSlot"/> instances.
    /// </summary>
    public static IReadOnlyList<BattleCardSlot> MapFromTemplateMatches(
        IReadOnlyList<TemplateMatch>? matches,
        int screenWidth,
        int screenHeight,
        Rect? cardBarRoi = null,
        string? forcedKind = null)
    {
        if (matches is null || matches.Count == 0 || screenWidth <= 0 || screenHeight <= 0)
        {
            return [];
        }

        Rect roi = ClampRoi(cardBarRoi ?? ComputeCardBarRoi(screenWidth, screenHeight), screenWidth, screenHeight);
        if (roi.Width <= 0 || roi.Height <= 0)
        {
            return [];
        }

        string? normalizedForced = string.IsNullOrWhiteSpace(forcedKind) ? null : ClassifyCardKind(forcedKind);
        List<ScoredSlot> candidates = [];

        for (int i = 0; i < matches.Count; i++)
        {
            TemplateMatch match = matches[i];
            if (!double.IsFinite(match.Score) || !ContainsPoint(roi, match.X, match.Y))
            {
                continue;
            }

            string? kind = normalizedForced ?? ClassifyCardKind(match.Name);
            if (kind is null)
            {
                continue;
            }

            int x = Math.Clamp(match.X, 0, screenWidth - 1);
            int y = Math.Clamp(match.Y, 0, screenHeight - 1);
            candidates.Add(new ScoredSlot(new BattleCardSlot(kind, x, y, 1, ExtractSlotLabel(match.Name)), match.Score));
        }

        return DeduplicateAndSort(candidates);
    }

    /// <summary>
    /// Safely discovers deployment bar slots using an optional <see cref="OnnxDetector"/>,
    /// <see cref="TemplateMatcher"/>, and/or <see cref="CardClassifier"/> (<c>coc_cards_v4.onnx</c>)
    /// against real <c>templates/cards/</c> folders (plus legacy <c>cards/troop|siege|hero|cc|spell</c> paths).
    /// Never crashes when any of them are absent or fail.
    /// </summary>
    public static IReadOnlyList<BattleCardSlot> DiscoverCardSlots(
        Mat? screen,
        TemplateMatcher? templates,
        OnnxDetector? detector = null,
        float onnxMinConfidence = DefaultMinOnnxConfidence,
        double templateThreshold = DefaultTemplateThreshold,
        bool includeDefaultFallback = true,
        CardClassifier? cardClassifier = null)
    {
        if (screen is null || screen.Empty())
        {
            return includeDefaultFallback ? [ComputeFallbackTroopSlot()] : [];
        }

        int width = screen.Cols;
        int height = screen.Rows;
        Rect cardBar = ComputeCardBarRoi(width, height, includeBottomMargin: true);
        List<ScoredSlot> collected = [];

        if (detector is not null)
        {
            try
            {
                IReadOnlyList<Detection> detections = detector.Detect(screen, confidenceThreshold: onnxMinConfidence);
                CollectDetectionSlots(detections, width, height, onnxMinConfidence, cardBar, collected);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Gracefully degrade to template discovery or fallback slot when ONNX fails.
            }
        }

        if (templates is not null && cardBar.Width > 0 && cardBar.Height > 0)
        {
            try
            {
                CollectTemplateSlots(templates, screen, cardBar, templateThreshold, width, height, collected);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Gracefully degrade when a template directory or PNG cannot be loaded.
            }
        }

        if (cardClassifier is not null && cardBar.Width > 0 && cardBar.Height > 0)
        {
            try
            {
                RefineAndDiscoverWithCardClassifier(cardClassifier, screen, width, height, collected);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Gracefully degrade when card classification fails.
            }
        }

        if (collected.Count > 0)
        {
            return DeduplicateAndSort(collected);
        }

        return includeDefaultFallback ? [ComputeFallbackTroopSlot(width, height)] : [];
    }

    private static void CollectDetectionSlots(
        IReadOnlyList<Detection>? detections,
        int screenWidth,
        int screenHeight,
        float minConfidence,
        Rect roi,
        List<ScoredSlot> output)
    {
        if (detections is null || detections.Count == 0)
        {
            return;
        }

        float cutoff = float.IsFinite(minConfidence) ? Math.Clamp(minConfidence, 0f, 1f) : DefaultMinOnnxConfidence;
        for (int i = 0; i < detections.Count; i++)
        {
            Detection det = detections[i];
            if (det is null || !float.IsFinite(det.Confidence) || det.Confidence < cutoff || !det.Box.IsValid)
            {
                continue;
            }

            string? kind = ClassifyCardKind(det.Label) ?? ClassifyCardKind(det.ClassName);
            if (kind is null || !ContainsPoint(roi, det.CenterX, det.CenterY))
            {
                continue;
            }

            int x = Math.Clamp((int)MathF.Round(det.CenterX), 0, screenWidth - 1);
            int y = Math.Clamp((int)MathF.Round(det.CenterY), 0, screenHeight - 1);
            string rawLabel = !string.IsNullOrWhiteSpace(det.Label) ? det.Label : det.ClassName;
            output.Add(new ScoredSlot(new BattleCardSlot(kind, x, y, 1, ExtractSlotLabel(rawLabel)), det.Confidence));
        }
    }

    private static void CollectTemplateSlots(
        TemplateMatcher templates,
        Mat screen,
        Rect cardBar,
        double threshold,
        int screenWidth,
        int screenHeight,
        List<ScoredSlot> output)
    {
        for (int i = 0; i < LegacyCardTemplateSources.Length; i++)
        {
            (string path, string kind) = LegacyCardTemplateSources[i];
            if (!templates.HasTemplate(path))
            {
                continue;
            }

            foreach (TemplateMatch hit in templates.FindAll(screen, path, threshold: threshold, region: cardBar, maxMatches: 8))
            {
                int x = Math.Clamp(hit.X, 0, screenWidth - 1);
                int y = Math.Clamp(hit.Y, 0, screenHeight - 1);
                output.Add(new ScoredSlot(new BattleCardSlot(kind, x, y, 1, ExtractSlotLabel(hit.Name)), hit.Score));
            }
        }

        for (int i = 0; i < RealCardTemplateSources.Length; i++)
        {
            (string path, string? forcedKind) = RealCardTemplateSources[i];
            if (!templates.HasTemplate(path))
            {
                continue;
            }

            foreach (TemplateMatch hit in templates.FindAll(screen, path, threshold: threshold, region: cardBar, maxMatches: 12))
            {
                string? kind = forcedKind ?? ClassifyCardKind(hit.Name);
                if (kind is null)
                {
                    continue;
                }

                int x = Math.Clamp(hit.X, 0, screenWidth - 1);
                int y = Math.Clamp(hit.Y, 0, screenHeight - 1);
                output.Add(new ScoredSlot(new BattleCardSlot(kind, x, y, 1, ExtractSlotLabel(hit.Name)), hit.Score));
            }
        }
    }

    private static void RefineAndDiscoverWithCardClassifier(
        CardClassifier classifier,
        Mat screen,
        int screenWidth,
        int screenHeight,
        List<ScoredSlot> collected)
    {
        Rect band = ComputeCardBarRoi(screenWidth, screenHeight, includeBottomMargin: false);
        if (band.Width < 20 || band.Height < 20)
        {
            return;
        }

        int cardW = Math.Max(20, (int)Math.Round(screenWidth * (91.0 / 1177.0)));

        // 1. Refine existing troop/spell slots whose labels are missing/generic or confirmed by coc_cards_v4.onnx.
        for (int i = 0; i < collected.Count; i++)
        {
            ScoredSlot existing = collected[i];
            if (!string.Equals(existing.Slot.Kind, "troop", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(existing.Slot.Kind, "spell", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int slotLeft = Math.Clamp(existing.Slot.X - (cardW / 2), 0, Math.Max(0, screenWidth - cardW));
            CardClassification? cls = classifier.ClassifyCardSlot(screen, slotLeft, band.Y, cardW, band.Height);
            if (cls is null)
            {
                continue;
            }

            string? kind = ClassifyCardKind(cls.Label);
            if (kind is null)
            {
                continue;
            }

            bool existingGeneric = string.IsNullOrWhiteSpace(existing.Slot.Label) ||
                                   string.Equals(existing.Slot.Label, "troop", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(existing.Slot.Label, "spell", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(existing.Slot.Label, "unit", StringComparison.OrdinalIgnoreCase);

            if (existingGeneric || string.Equals(existing.Slot.Label, cls.Label, StringComparison.OrdinalIgnoreCase))
            {
                collected[i] = new ScoredSlot(
                    existing.Slot with { Kind = kind, Label = cls.Label },
                    Math.Max(existing.Score, cls.Score));
            }
        }

        // 2. Discover additional uncollected troop/spell slots using vertical card edges in the bar band.
        List<int> edges = FindCardEdgeColumns(screen, band);
        if (edges.Count < 2)
        {
            return;
        }

        int minW = Math.Max(16, (int)Math.Round(cardW * 0.85));
        int maxW = Math.Max(minW + 2, (int)Math.Round(cardW * 1.15));

        for (int i = 0; i < edges.Count; i++)
        {
            int left = edges[i];
            for (int j = i + 1; j < edges.Count; j++)
            {
                int w = edges[j] - left;
                if (w < minW)
                {
                    continue;
                }
                if (w > maxW)
                {
                    break;
                }

                int centerX = Math.Clamp(band.X + left + (w / 2), 0, screenWidth - 1);
                int centerY = Math.Clamp(band.Y + (band.Height / 2), 0, screenHeight - 1);

                bool alreadyCollected = false;
                for (int k = 0; k < collected.Count; k++)
                {
                    if (Math.Abs(collected[k].Slot.X - centerX) < MinSlotSpacingX)
                    {
                        alreadyCollected = true;
                        break;
                    }
                }

                if (alreadyCollected)
                {
                    continue;
                }

                CardClassification? cls = classifier.ClassifyCardSlot(screen, left, band.Y, w, band.Height);
                if (cls is null)
                {
                    continue;
                }

                string? kind = ClassifyCardKind(cls.Label);
                if (kind is null)
                {
                    continue;
                }

                collected.Add(new ScoredSlot(new BattleCardSlot(kind, centerX, centerY, 1, cls.Label), cls.Score));
            }
        }
    }

    private static List<int> FindCardEdgeColumns(Mat screen, Rect band)
    {
        using var bandView = new Mat(screen, band);
        using var gray = new Mat();
        if (bandView.Channels() == 3)
        {
            Cv2.CvtColor(bandView, gray, ColorConversionCodes.BGR2GRAY);
        }
        else if (bandView.Channels() == 4)
        {
            Cv2.CvtColor(bandView, gray, ColorConversionCodes.BGRA2GRAY);
        }
        else
        {
            bandView.CopyTo(gray);
        }

        int rows = gray.Rows;
        int cols = gray.Cols;
        if (rows <= 0 || cols < 2)
        {
            return [];
        }

        int total = rows * cols;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            if (gray.IsContinuous())
            {
                Marshal.Copy(gray.Data, buffer, 0, total);
            }
            else
            {
                using Mat contiguous = gray.Clone();
                Marshal.Copy(contiguous.Data, buffer, 0, total);
            }

            int minEdgeRows = Math.Max(1, (int)Math.Ceiling(rows * 0.45));
            List<int> edges = [];

            for (int x = 0; x < cols - 1; x++)
            {
                int hits = 0;
                for (int y = 0; y < rows; y++)
                {
                    int idx = (y * cols) + x;
                    if (Math.Abs(buffer[idx + 1] - buffer[idx]) > 40)
                    {
                        hits++;
                    }
                }

                if (hits >= minEdgeRows)
                {
                    if (edges.Count == 0 || x - edges[^1] > 3)
                    {
                        edges.Add(x);
                    }
                }
            }

            return edges;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static IReadOnlyList<BattleCardSlot> DeduplicateAndSort(List<ScoredSlot> candidates)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        candidates.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = a.Slot.X.CompareTo(b.Slot.X);
            if (cmp != 0) return cmp;
            return a.Slot.Y.CompareTo(b.Slot.Y);
        });

        List<BattleCardSlot> kept = new(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            BattleCardSlot candidate = candidates[i].Slot;
            bool overlaps = false;
            for (int j = 0; j < kept.Count; j++)
            {
                BattleCardSlot existing = kept[j];
                if (Math.Abs(candidate.X - existing.X) < MinSlotSpacingX &&
                    Math.Abs(candidate.Y - existing.Y) < MinSlotSpacingY)
                {
                    overlaps = true;
                    break;
                }
            }

            if (!overlaps)
            {
                kept.Add(candidate);
            }
        }

        kept.Sort(static (a, b) =>
        {
            int cmp = a.X.CompareTo(b.X);
            return cmp != 0 ? cmp : a.Y.CompareTo(b.Y);
        });

        return kept;
    }

    private static Rect ClampRoi(Rect roi, int width, int height)
    {
        if (roi.Width <= 0 || roi.Height <= 0)
        {
            return new Rect(0, 0, 0, 0);
        }

        int x0 = Math.Clamp(roi.X, 0, width);
        int y0 = Math.Clamp(roi.Y, 0, height);
        int x1 = Math.Clamp(roi.X + roi.Width, 0, width);
        int y1 = Math.Clamp(roi.Y + roi.Height, 0, height);
        return x1 > x0 && y1 > y0 ? new Rect(x0, y0, x1 - x0, y1 - y0) : new Rect(0, 0, 0, 0);
    }

    private static bool ContainsPoint(Rect roi, float x, float y) =>
        x >= roi.X && x < roi.X + roi.Width && y >= roi.Y && y < roi.Y + roi.Height;

    private static string NormalizePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string normalized = value.Trim().Replace('\\', '/').Trim('/');
        if (normalized.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }

        return normalized.ToLowerInvariant();
    }

    private static string StripVariantSuffix(string name)
    {
        int len = name.Length;
        if (len >= 3 && name[len - 2] == '_' && char.IsAsciiDigit(name[len - 1]))
        {
            return name[..(len - 2)];
        }

        return name;
    }

    private static bool IsNumericVariant(string segment)
    {
        if (segment.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < segment.Length; i++)
        {
            if (!char.IsAsciiDigit(segment[i]))
            {
                return false;
            }
        }

        return true;
    }
}
