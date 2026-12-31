using System.Globalization;
using System.Text;

namespace CocAutoplay.App.Services;

/// <summary>
/// Editable subset of a per-account <c>farmbot.toml</c> profile.
/// Defaults match <c>farmbot/config.py</c>.
/// </summary>
public sealed record ProfileEditableConfig(
    int SearchMinDark = 0,
    bool UpgradeEnabled = false,
    bool UpgradeHeroes = true,
    bool UpgradeBuildings = true,
    bool BotClaimTraderFree = false,
    bool BotClaimShopFree = false,
    bool BotWarnSnow = true);

public sealed record ProfileConfigSaveResult(bool Success, string Message, string? BackupPath = null);

/// <summary>
/// Safe, minimal, line-preserving TOML editor for the 7 user-editable account settings.
/// Never discards comments, blank lines, unrelated sections/keys, or inline trailing comments.
/// Always creates a <c>.bak</c> copy before saving and replaces the target atomically via temp+move.
/// </summary>
public static class ProfileConfigEditor
{
    public const string SearchSection = "search";
    public const string UpgradeSection = "upgrade";
    public const string BotSection = "bot";

    public static string? ResolveConfigPath(string? workspaceRoot, string? instanceDir, string accountName)
    {
        if (!string.IsNullOrWhiteSpace(instanceDir))
        {
            var instPath = Path.Combine(instanceDir, "farmbot.toml");
            if (File.Exists(instPath))
                return instPath;
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && !string.IsNullOrWhiteSpace(accountName))
        {
            var profilePath = Path.Combine(workspaceRoot, "profiles", $"{accountName}.toml");
            if (File.Exists(profilePath))
                return profilePath;
        }

        return null;
    }

    public static string FormatDisplayPath(string? workspaceRoot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "No farmbot.toml";

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            try
            {
                var rel = Path.GetRelativePath(workspaceRoot, path);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                    return rel.Replace('\\', '/');
            }
            catch
            {
                // Fall back to file name.
            }
        }

        return Path.GetFileName(path);
    }

    public static bool TryLoadFromFile(string path, out ProfileEditableConfig config, out string error)
    {
        config = new ProfileEditableConfig();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "Config file not found.";
            return false;
        }

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            config = ParseToml(text);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Read failed: {ex.Message}";
            return false;
        }
    }

    public static ProfileEditableConfig ParseToml(string content)
    {
        var minDark = 0;
        var upgradeEnabled = false;
        var upgradeHeroes = true;
        var upgradeBuildings = true;
        var claimTraderFree = false;
        var claimShopFree = false;
        var warnSnow = true;

        var section = string.Empty;
        string? multilineQuote = null;
        var lines = SplitLines(content, out _, out _);

        foreach (var raw in lines)
        {
            if (multilineQuote is not null)
            {
                UpdateMultilineState(raw, ref multilineQuote);
                continue;
            }

            if (TryParseSectionHeader(raw, out var nextSection))
            {
                section = nextSection;
                continue;
            }

            if (!TryParseKeyValueLine(raw, out var key, out var valueToken, out _, out _))
            {
                UpdateMultilineState(raw, ref multilineQuote);
                continue;
            }

            UpdateMultilineState(valueToken, ref multilineQuote);

            var value = valueToken.Trim();
            switch (section)
            {
                case SearchSection when key == "min_dark":
                    if (TryParseTomlInt(value, out var parsedInt))
                        minDark = Math.Max(0, parsedInt);
                    break;
                case UpgradeSection when key == "enabled":
                    if (TryParseTomlBool(value, out var bUp))
                        upgradeEnabled = bUp;
                    break;
                case UpgradeSection when key == "heroes":
                    if (TryParseTomlBool(value, out var bHero))
                        upgradeHeroes = bHero;
                    break;
                case UpgradeSection when key == "buildings":
                    if (TryParseTomlBool(value, out var bBld))
                        upgradeBuildings = bBld;
                    break;
                case BotSection when key == "claim_trader_free":
                    if (TryParseTomlBool(value, out var bTrader))
                        claimTraderFree = bTrader;
                    break;
                case BotSection when key == "claim_shop_free":
                    if (TryParseTomlBool(value, out var bShop))
                        claimShopFree = bShop;
                    break;
                case BotSection when key == "warn_snow":
                    if (TryParseTomlBool(value, out var bSnow))
                        warnSnow = bSnow;
                    break;
            }
        }

        return new ProfileEditableConfig(
            SearchMinDark: minDark,
            UpgradeEnabled: upgradeEnabled,
            UpgradeHeroes: upgradeHeroes,
            UpgradeBuildings: upgradeBuildings,
            BotClaimTraderFree: claimTraderFree,
            BotClaimShopFree: claimShopFree,
            BotWarnSnow: warnSnow);
    }

    public static string ApplyEdits(string content, ProfileEditableConfig values)
    {
        if (values.SearchMinDark < 0)
            throw new ArgumentOutOfRangeException(nameof(values), "search.min_dark must be >= 0.");

        var desired = new List<(string Section, string Key, string Value)>
        {
            (SearchSection, "min_dark", values.SearchMinDark.ToString(CultureInfo.InvariantCulture)),
            (UpgradeSection, "enabled", FormatBool(values.UpgradeEnabled)),
            (UpgradeSection, "heroes", FormatBool(values.UpgradeHeroes)),
            (UpgradeSection, "buildings", FormatBool(values.UpgradeBuildings)),
            (BotSection, "claim_trader_free", FormatBool(values.BotClaimTraderFree)),
            (BotSection, "claim_shop_free", FormatBool(values.BotClaimShopFree)),
            (BotSection, "warn_snow", FormatBool(values.BotWarnSnow)),
        };

        var lines = SplitLines(content, out var newline, out var hadTrailingNewline);
        var updated = new HashSet<(string Section, string Key)>();
        var desiredLookup = desired.ToDictionary(static d => (d.Section, d.Key), static d => d.Value);

        // Pass 1: update existing keys strictly in-place, keeping indentation, spacing, and inline comments.
        var currentSection = string.Empty;
        string? multilineQuote = null;
        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            if (multilineQuote is not null)
            {
                UpdateMultilineState(raw, ref multilineQuote);
                continue;
            }

            if (TryParseSectionHeader(raw, out var nextSection))
            {
                currentSection = nextSection;
                continue;
            }

            if (!TryParseKeyValueLine(raw, out var key, out var valueToken, out var valueStart, out var valueEnd))
            {
                UpdateMultilineState(raw, ref multilineQuote);
                continue;
            }

            if (UpdateMultilineState(valueToken, ref multilineQuote))
                continue;

            var id = (currentSection, key);
            if (!desiredLookup.TryGetValue(id, out var newValue))
                continue;

            lines[i] = string.Concat(raw.AsSpan(0, valueStart), newValue, raw.AsSpan(valueEnd));
            updated.Add(id);
        }

        // Pass 2: insert missing keys inside existing sections right after their last non-blank line.
        var missingBySection = desired
            .Where(d => !updated.Contains((d.Section, d.Key)))
            .GroupBy(static d => d.Section, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.Ordinal);

        if (missingBySection.Count > 0)
        {
            var sectionsFound = new HashSet<string>(StringComparer.Ordinal);
            var sectionRanges = FindSectionRanges(lines);

            // Insert from bottom of file upwards so indices never shift under earlier sections.
            for (var r = sectionRanges.Count - 1; r >= 0; r--)
            {
                var (secName, _, endIdx) = sectionRanges[r];
                sectionsFound.Add(secName);
                if (!missingBySection.TryGetValue(secName, out var toInsert))
                    continue;

                var insertAt = endIdx;
                while (insertAt > sectionRanges[r].HeaderIdx + 1 && string.IsNullOrWhiteSpace(lines[insertAt - 1]))
                    insertAt--;

                var newLines = toInsert.Select(static item => $"{item.Key} = {item.Value}").ToList();
                lines.InsertRange(insertAt, newLines);
                missingBySection.Remove(secName);
            }

            // Pass 3: append entirely missing sections in canonical order.
            foreach (var secName in new[] { SearchSection, UpgradeSection, BotSection })
            {
                if (!missingBySection.TryGetValue(secName, out var toAppend))
                    continue;

                if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
                    lines.Add(string.Empty);

                lines.Add($"[{secName}]");
                foreach (var item in toAppend)
                    lines.Add($"{item.Key} = {item.Value}");
            }
        }

        var result = string.Join(newline, lines);
        if (hadTrailingNewline && (lines.Count == 0 || !result.EndsWith(newline, StringComparison.Ordinal)))
            result += newline;
        return result;
    }

    public static ProfileConfigSaveResult SaveToFile(string path, ProfileEditableConfig values)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new ProfileConfigSaveResult(false, "No config file path.");

        if (values.SearchMinDark < 0)
            return new ProfileConfigSaveResult(false, "min_dark must be 0 or higher.");

        if (!File.Exists(path))
            return new ProfileConfigSaveResult(false, "Config file does not exist.");

        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return new ProfileConfigSaveResult(false, "Config directory unavailable.");

        var tempPath = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        var backupPath = path + ".bak";

        try
        {
            var original = File.ReadAllText(path, Encoding.UTF8);
            var updated = ApplyEdits(original, values);

            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                sw.Write(updated);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }

            // Create/refresh backup only after the replacement temp file is fully flushed on disk.
            File.Copy(path, backupPath, overwrite: true);
            File.Move(tempPath, path, overwrite: true);
            return new ProfileConfigSaveResult(true, "Saved (.bak created)", backupPath);
        }
        catch (Exception ex)
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort temp cleanup.
            }

            return new ProfileConfigSaveResult(false, $"Save failed: {ex.Message}");
        }
    }

    private static string FormatBool(bool value) => value ? "true" : "false";

    private static bool TryParseTomlBool(string value, out bool result)
    {
        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
        {
            result = true;
            return true;
        }
        if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
        {
            result = false;
            return true;
        }
        result = false;
        return false;
    }

    private static bool TryParseTomlInt(string value, out int result)
    {
        var clean = value.Replace("_", string.Empty, StringComparison.Ordinal);
        return int.TryParse(clean, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result);
    }

    private static List<string> SplitLines(string content, out string newline, out bool hadTrailingNewline)
    {
        newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        hadTrailingNewline = content.EndsWith('\n');

        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (hadTrailingNewline && normalized.EndsWith('\n'))
            normalized = normalized[..^1];

        if (normalized.Length == 0 && !hadTrailingNewline)
            return [];

        return [.. normalized.Split('\n')];
    }

    private static List<(string Name, int HeaderIdx, int EndIdx)> FindSectionRanges(List<string> lines)
    {
        var ranges = new List<(string Name, int HeaderIdx, int EndIdx)>();
        var headers = new List<(string Name, int Idx)>();
        string? multilineQuote = null;
        for (var i = 0; i < lines.Count; i++)
        {
            if (multilineQuote is not null)
            {
                UpdateMultilineState(lines[i], ref multilineQuote);
                continue;
            }

            if (TryParseSectionHeader(lines[i], out var name))
            {
                headers.Add((name, i));
                continue;
            }

            UpdateMultilineState(lines[i], ref multilineQuote);
        }

        for (var i = 0; i < headers.Count; i++)
        {
            var endIdx = i + 1 < headers.Count ? headers[i + 1].Idx : lines.Count;
            ranges.Add((headers[i].Name, headers[i].Idx, endIdx));
        }

        return ranges;
    }

    private static bool UpdateMultilineState(string line, ref string? activeDelimiter)
    {
        var started = false;
        var inDouble = false;
        var inSingle = false;

        for (var i = 0; i < line.Length; i++)
        {
            if (activeDelimiter is not null)
            {
                if (activeDelimiter == "\"\"\"" && line[i] == '\\' && i + 1 < line.Length)
                {
                    i++;
                    continue;
                }

                if (line.AsSpan(i).StartsWith(activeDelimiter, StringComparison.Ordinal))
                {
                    i += 2;
                    activeDelimiter = null;
                }
                continue;
            }

            var c = line[i];
            if (inDouble)
            {
                if (c == '\\' && i + 1 < line.Length)
                    i++;
                else if (c == '"')
                    inDouble = false;
            }
            else if (inSingle)
            {
                if (c == '\'')
                    inSingle = false;
            }
            else if (c == '#')
            {
                break;
            }
            else if (c == '"' && line.AsSpan(i).StartsWith("\"\"\"", StringComparison.Ordinal))
            {
                activeDelimiter = "\"\"\"";
                started = true;
                i += 2;
            }
            else if (c == '\'' && line.AsSpan(i).StartsWith("'''", StringComparison.Ordinal))
            {
                activeDelimiter = "'''";
                started = true;
                i += 2;
            }
            else if (c == '"')
            {
                inDouble = true;
            }
            else if (c == '\'')
            {
                inSingle = true;
            }
        }

        return started;
    }

    private static bool TryParseSectionHeader(string raw, out string sectionName)
    {
        sectionName = string.Empty;
        var span = raw.AsSpan().TrimStart();
        if (span.IsEmpty || span[0] != '[')
            return false;

        // Ignore array-of-tables headers [[foo]] for standard section matching.
        if (span.Length > 1 && span[1] == '[')
            return false;

        var closeIdx = span.IndexOf(']');
        if (closeIdx <= 1)
            return false;

        var trailing = span[(closeIdx + 1)..].TrimStart();
        if (!trailing.IsEmpty && trailing[0] != '#')
            return false;

        var inner = span[1..closeIdx].Trim();
        if (inner.IsEmpty)
            return false;

        sectionName = inner.ToString().ToLowerInvariant();
        return true;
    }

    private static bool TryParseKeyValueLine(
        string raw,
        out string key,
        out string valueToken,
        out int valueStart,
        out int valueEnd)
    {
        key = string.Empty;
        valueToken = string.Empty;
        valueStart = 0;
        valueEnd = 0;

        var i = 0;
        while (i < raw.Length && (raw[i] == ' ' || raw[i] == '\t'))
            i++;

        if (i >= raw.Length || raw[i] == '#' || raw[i] == '[')
            return false;

        var eqIdx = raw.IndexOf('=', i);
        if (eqIdx <= i)
            return false;

        var keySpan = raw.AsSpan(i, eqIdx - i).Trim();
        if (keySpan.IsEmpty || keySpan.Contains(' ') || keySpan.Contains('"') || keySpan.Contains('\''))
            return false;

        var vs = eqIdx + 1;
        while (vs < raw.Length && (raw[vs] == ' ' || raw[vs] == '\t'))
            vs++;

        if (vs >= raw.Length || raw[vs] == '#')
            return false;

        var commentIdx = FindInlineCommentIndex(raw, vs);
        var ve = commentIdx >= 0 ? commentIdx : raw.Length;
        while (ve > vs && (raw[ve - 1] == ' ' || raw[ve - 1] == '\t'))
            ve--;

        if (ve <= vs)
            return false;

        key = keySpan.ToString().ToLowerInvariant();
        valueStart = vs;
        valueEnd = ve;
        valueToken = raw[vs..ve];
        return true;
    }

    private static int FindInlineCommentIndex(string line, int startIdx)
    {
        var inDouble = false;
        var inSingle = false;
        var bracketDepth = 0;

        for (var i = startIdx; i < line.Length; i++)
        {
            var c = line[i];
            if (inDouble)
            {
                if (c == '\\' && i + 1 < line.Length)
                    i++;
                else if (c == '"')
                    inDouble = false;
            }
            else if (inSingle)
            {
                if (c == '\'')
                    inSingle = false;
            }
            else
            {
                if (c == '"') inDouble = true;
                else if (c == '\'') inSingle = true;
                else if (c == '[') bracketDepth++;
                else if (c == ']' && bracketDepth > 0) bracketDepth--;
                else if (c == '#' && bracketDepth == 0) return i;
            }
        }

        return -1;
    }
}
