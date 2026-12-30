using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CocAutoplay.Core;

public sealed class System2Config
{
    public const double DefaultTimeoutSeconds = 15.0;
    public const double DefaultCooldownSeconds = 30.0;
    public const int DefaultMaxCallsPerHour = 20;

    public string Url { get; }
    public string Model { get; }
    public string ApiKey { get; }
    public double TimeoutSeconds { get; }
    public double CooldownSeconds { get; }
    public int MaxCallsPerHour { get; }

    public System2Config(
        string url = "",
        string model = "",
        string apiKey = "",
        double timeoutSeconds = DefaultTimeoutSeconds,
        double cooldownSeconds = DefaultCooldownSeconds,
        int maxCallsPerHour = DefaultMaxCallsPerHour)
    {
        Url = (url ?? "").Trim();
        Model = (model ?? "").Trim();
        var rawKey = apiKey ?? "";
        ApiKey = System2Advisor.HasControlChars(rawKey) ? rawKey : rawKey.Trim();
        TimeoutSeconds = double.IsFinite(timeoutSeconds) && timeoutSeconds >= 0.1
            ? timeoutSeconds
            : DefaultTimeoutSeconds;
        CooldownSeconds = double.IsFinite(cooldownSeconds) && cooldownSeconds >= 0.0
            ? cooldownSeconds
            : DefaultCooldownSeconds;
        MaxCallsPerHour = maxCallsPerHour >= 0 ? maxCallsPerHour : DefaultMaxCallsPerHour;
    }

    public bool HasInvalidApiKey => System2Advisor.HasControlChars(ApiKey);

    public bool Enabled =>
        !string.IsNullOrWhiteSpace(Model)
        && System2Advisor.IsValidHttpUrl(Url)
        && !HasInvalidApiKey;

    public Uri GetEndpointUri() => System2Advisor.BuildEndpointUri(Url);

    public override string ToString() =>
        $"System2Config(Url={System2Advisor.SafeUrlLabel(Url)}, Model={Model}, ApiKey={(string.IsNullOrEmpty(ApiKey) ? "(unset)" : "(set)")})";

    public static System2Config FromEnvironment(IReadOnlyDictionary<string, string?>? env = null)
    {
        string Get(string key) =>
            env is not null
                ? (env.TryGetValue(key, out var val) ? val ?? "" : "")
                : (Environment.GetEnvironmentVariable(key) ?? "");

        return new System2Config(
            url: Get("COCFARM_VLM_URL"),
            model: Get("COCFARM_VLM_MODEL"),
            apiKey: Get("COCFARM_VLM_API_KEY"),
            timeoutSeconds: ParseDouble(Get("COCFARM_VLM_TIMEOUT"), DefaultTimeoutSeconds, 0.1),
            cooldownSeconds: ParseDouble(Get("COCFARM_VLM_COOLDOWN"), DefaultCooldownSeconds, 0.0),
            maxCallsPerHour: ParseInt(Get("COCFARM_VLM_MAX_CALLS_PER_HOUR"), DefaultMaxCallsPerHour, 0));
    }

    private static double ParseDouble(string raw, double fallback, double minimum)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return fallback;
        }
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed)
            && parsed >= minimum
            ? parsed
            : fallback;
    }

    private static int ParseInt(string raw, int fallback, int minimum)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return fallback;
        }
        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= minimum
            ? parsed
            : fallback;
    }
}

/// <summary>
/// Optional rate-limited, cached System 2 VLM fallback advisor (OpenAI-compatible
/// chat-completions API). Safe-disabled by default when env vars are unset.
/// Mirrors <c>farmbot/system2.py</c>.
/// </summary>
public sealed partial class System2Advisor : IDisposable
{
    public static readonly IReadOnlySet<string> AllowedTriggers = new HashSet<string>(StringComparer.Ordinal)
    {
        "unknown_popup", "ocr_failure", "stuck_screen", "chrome_intruder"
    };

    public static readonly IReadOnlySet<string> AllowedActions = new HashSet<string>(StringComparer.Ordinal)
    {
        "noop", "dismiss", "tap", "back", "relaunch_game", "ocr_text"
    };

    public static readonly IReadOnlySet<string> AllowedSources = new HashSet<string>(StringComparer.Ordinal)
    {
        "system2", "disabled", "cached", "rate_limited", "error"
    };

    public const int DefaultWidth = 860;
    public const int DefaultHeight = 672;
    public const double HourSeconds = 3600.0;
    public const int MaxResponseBytes = 2_000_000;
    public const int MaxFrameBytes = 10_000_000;
    public const int MaxCacheEntries = 128;
    public const int MaxContextEvents = 16;
    public const int MaxContextLen = 4_000;
    public const int MaxRecallLen = 1_500;
    public const int MaxReasonLen = 240;
    public const int MaxTextLen = 500;
    public const int MaxTokens = 256;

    private const string SystemPrompt =
        "You are the System 2 visual fallback for an Android game automation bot (Clash of Clans). " +
        "Analyze the screenshot and context, then respond with a single JSON object matching this strict schema:\n" +
        "{\"action\": one of [\"noop\", \"dismiss\", \"tap\", \"back\", \"relaunch_game\", \"ocr_text\"], " +
        "\"reason\": short string, \"x\": integer pixel x within screen bounds or null, " +
        "\"y\": integer pixel y within screen bounds or null, " +
        "\"text\": string (extracted text for ocr_text, else \"\"), \"confidence\": number between 0.0 and 1.0}.\n" +
        "Return JSON only, with no markdown or extra prose.";

    private readonly Lock _lock = new();
    private readonly Func<double> _clock;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _transport;
    private readonly HttpClient? _ownedClient;
    private readonly Queue<double> _callTimes = new();
    private readonly LinkedList<(string Key, double Timestamp)> _hashOrder = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, double Timestamp)>> _lastByHash =
        new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, double Timestamp, System2Decision Decision)> _cacheOrder = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, double Timestamp, System2Decision Decision)>> _cache =
        new(StringComparer.Ordinal);
    private bool _disposed;

    public System2Config Config { get; }

    public System2Advisor(
        System2Config? config = null,
        Func<double>? clock = null,
        HttpMessageHandler? handler = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? transport = null)
    {
        Config = config ?? System2Config.FromEnvironment();
        _clock = clock ?? MonotonicSeconds;
        _transport = transport;

        if (transport is null && Config.Enabled)
        {
            var endpoint = Config.GetEndpointUri();
            var effectiveHandler = handler ?? CreateHttpHandler(endpoint);
            _ownedClient = new HttpClient(effectiveHandler, disposeHandler: handler is null)
            {
                Timeout = TimeSpan.FromSeconds(Config.TimeoutSeconds)
            };
        }
    }

    public int CacheCount
    {
        get
        {
            lock (_lock)
            {
                return _cache.Count;
            }
        }
    }

    public int LastHashCount
    {
        get
        {
            lock (_lock)
            {
                return _lastByHash.Count;
            }
        }
    }

    /// <summary>
    /// Creates an <see cref="HttpClientHandler"/> that disables redirects (preventing
    /// Authorization header leakage) and bypasses system proxies for loopback VLM hosts.
    /// </summary>
    public static HttpClientHandler CreateHttpHandler(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = !IsLoopbackHost(endpoint.Host)
        };
    }

    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }
        var cleaned = host.Trim().Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (cleaned == "localhost")
        {
            return true;
        }
        return IPAddress.TryParse(cleaned, out var ip) && IPAddress.IsLoopback(ip);
    }

    public static bool HasControlChars(string? value) =>
        value is not null && (value.Contains('\r') || value.Contains('\n'));

    public static string RedactSecret(string? text, string? secret)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        if (string.IsNullOrEmpty(secret))
        {
            return text;
        }
        return text.Replace(secret, "<hidden>", StringComparison.Ordinal);
    }

    public static bool IsValidHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }
        var trimmed = url.Trim();
        if (trimmed.Any(char.IsWhiteSpace))
        {
            return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }
        return (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrEmpty(uri.Host);
    }

    public static Uri BuildEndpointUri(string? url)
    {
        if (!IsValidHttpUrl(url))
        {
            throw new ArgumentException("VLM URL must use http:// or https:// with a valid host.", nameof(url));
        }

        var trimmed = url!.Trim().TrimEnd('/');
        var uri = new Uri(trimmed, UriKind.Absolute);
        var pathTrimmed = uri.AbsolutePath.TrimEnd('/');
        string normalized;
        if (pathTrimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            normalized = trimmed;
        }
        else if (pathTrimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            normalized = BuildWithPath(uri, pathTrimmed + "/chat/completions");
        }
        else
        {
            normalized = BuildWithPath(uri, pathTrimmed + "/v1/chat/completions");
        }
        return new Uri(normalized, UriKind.Absolute);
    }

    public static string SafeUrlLabel(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return "<invalid-url>";
        }
        var port = uri.IsDefaultPort ? "" : $":{uri.Port}";
        return $"{uri.Scheme.ToLowerInvariant()}://{uri.Host}{port}";
    }

    [ThreadStatic]
    private static StringBuilder? t_contextSb;

    public static string BuildSharedContext(IEnumerable<HistoryEvent>? recentEvents, string trigger)
    {
        if (recentEvents is null)
        {
            return $"trigger={trigger}\nrecent_events: none";
        }

        IReadOnlyList<HistoryEvent>? list = recentEvents as IReadOnlyList<HistoryEvent>;
        HistoryEvent[]? ring = null;
        var start = 0;
        var count = 0;

        if (list is not null)
        {
            count = Math.Min(list.Count, MaxContextEvents);
            start = list.Count - count;
        }
        else
        {
            ring = new HistoryEvent[MaxContextEvents];
            var writeIdx = 0;
            foreach (var ev in recentEvents)
            {
                ring[writeIdx] = ev;
                writeIdx = (writeIdx + 1) % MaxContextEvents;
                if (count < MaxContextEvents)
                {
                    count++;
                }
                else
                {
                    start = writeIdx;
                }
            }
        }

        if (count == 0)
        {
            return $"trigger={trigger}\nrecent_events: none";
        }

        var sb = t_contextSb;
        if (sb is null)
        {
            sb = new StringBuilder(512);
        }
        else
        {
            t_contextSb = null;
            sb.Clear();
        }

        try
        {
            Span<int> lineStarts = stackalloc int[MaxContextEvents];
            Span<int> lineLengths = stackalloc int[MaxContextEvents];
            Span<char> numBuf = stackalloc char[64];
            var lineCount = 0;

            for (var i = 0; i < count; i++)
            {
                var ev = list is not null ? list[start + i] : ring![(start + i) % MaxContextEvents];
                var lineStart = sb.Length;
                sb.Append("- ");
                if (AppendEventLine(sb, ev, numBuf))
                {
                    lineStarts[lineCount] = lineStart;
                    lineLengths[lineCount] = sb.Length - lineStart;
                    lineCount++;
                }
                else
                {
                    sb.Length = lineStart;
                }
            }

            if (lineCount == 0)
            {
                return $"trigger={trigger}\nrecent_events: none";
            }

            const string triggerPrefix = "trigger=";
            const string eventsHeader = "\nrecent_events:\n";
            var triggerSpan = trigger.AsSpan();
            var headerLen = triggerPrefix.Length + triggerSpan.Length;
            var budget = MaxContextLen - headerLen - 20;

            var firstKept = lineCount;
            var singleTruncLen = -1;
            var linesTotalLen = 0;

            for (var i = lineCount - 1; i >= 0; i--)
            {
                var len = lineLengths[i];
                var cost = len + 1;
                if (firstKept < lineCount && cost > budget)
                {
                    break;
                }
                if (cost > budget)
                {
                    firstKept = i;
                    singleTruncLen = Math.Min(len, Math.Max(0, budget));
                    linesTotalLen = singleTruncLen;
                    break;
                }
                firstKept = i;
                budget -= cost;
                linesTotalLen += linesTotalLen == 0 ? len : len + 1;
            }

            var totalLen = headerLen + eventsHeader.Length + linesTotalLen;
            char[]? rented = null;
            Span<char> dest = totalLen <= 1024
                ? stackalloc char[totalLen]
                : (rented = ArrayPool<char>.Shared.Rent(totalLen));

            try
            {
                var pos = 0;
                triggerPrefix.AsSpan().CopyTo(dest[pos..]);
                pos += triggerPrefix.Length;
                triggerSpan.CopyTo(dest[pos..]);
                pos += triggerSpan.Length;
                eventsHeader.AsSpan().CopyTo(dest[pos..]);
                pos += eventsHeader.Length;

                if (singleTruncLen >= 0)
                {
                    if (singleTruncLen > 0)
                    {
                        sb.CopyTo(lineStarts[firstKept], dest[pos..(pos + singleTruncLen)], singleTruncLen);
                        pos += singleTruncLen;
                    }
                }
                else
                {
                    for (var i = firstKept; i < lineCount; i++)
                    {
                        if (i > firstKept)
                        {
                            dest[pos++] = '\n';
                        }
                        var len = lineLengths[i];
                        sb.CopyTo(lineStarts[i], dest[pos..(pos + len)], len);
                        pos += len;
                    }
                }

                return new string(dest[..pos]);
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<char>.Shared.Return(rented);
                }
            }
        }
        finally
        {
            sb.Clear();
            if (sb.Capacity <= MaxContextLen * 2)
            {
                t_contextSb = sb;
            }
        }
    }

    public bool ShouldEscalate(string trigger, string? screenHash = null)
    {
        if (!Config.Enabled || !AllowedTriggers.Contains(trigger) || Config.MaxCallsPerHour <= 0)
        {
            return false;
        }

        var now = _clock();
        lock (_lock)
        {
            PruneUnlocked(now);
            if (_callTimes.Count >= Config.MaxCallsPerHour)
            {
                return false;
            }
            if (!string.IsNullOrEmpty(screenHash) && Config.CooldownSeconds > 0.0)
            {
                var key = MakeCacheKey(trigger, screenHash);
                if (_lastByHash.TryGetValue(key, out var node) && (now - node.Value.Timestamp) < Config.CooldownSeconds)
                {
                    return false;
                }
            }
            return true;
        }
    }

    public async Task<System2Decision> AnalyzeAsync(
        byte[]? framePngBytes,
        string trigger,
        string contextSummary = "",
        int screenWidth = DefaultWidth,
        int screenHeight = DefaultHeight,
        Func<string, string?>? recallFn = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!Config.Enabled)
        {
            var reason = Config.HasInvalidApiKey
                ? "invalid VLM API key"
                : (!string.IsNullOrEmpty(Config.Url) && !string.IsNullOrEmpty(Config.Model)
                    ? "invalid VLM URL scheme"
                    : "system2 disabled");
            return new System2Decision(action: "noop", reason: reason, source: "disabled");
        }

        if (!AllowedTriggers.Contains(trigger))
        {
            return new System2Decision(
                action: "noop",
                reason: Truncate($"disallowed trigger: {trigger}", MaxReasonLen),
                source: "error");
        }

        if (screenWidth <= 0 || screenHeight <= 0)
        {
            return new System2Decision(action: "noop", reason: "invalid screen size", source: "error");
        }

        if (framePngBytes is null || framePngBytes.Length == 0)
        {
            return new System2Decision(action: "noop", reason: "frame encoding failed: empty frame", source: "error");
        }

        if (framePngBytes.Length > MaxFrameBytes)
        {
            return new System2Decision(action: "noop", reason: "frame exceeds maximum allowed size", source: "error");
        }

        Uri endpoint;
        try
        {
            endpoint = Config.GetEndpointUri();
        }
        catch (ArgumentException)
        {
            return new System2Decision(action: "noop", reason: "invalid VLM URL", source: "disabled");
        }

        var frameHash = Convert.ToHexStringLower(SHA256.HashData(framePngBytes));
        var cacheKey = MakeCacheKey(trigger, frameHash);
        var now = _clock();

        var (slotState, cached) = ReserveOrGetCached(cacheKey, now);
        if (slotState == SlotState.Cached && cached is not null)
        {
            return cached;
        }
        if (slotState == SlotState.RateLimited)
        {
            return new System2Decision(
                action: "noop",
                reason: "system2 cooldown or hourly limit reached",
                source: "rate_limited");
        }

        var recalledText = "";
        if (recallFn is not null)
        {
            try
            {
                recalledText = Truncate(recallFn(trigger) ?? "", MaxRecallLen);
            }
            catch
            {
                recalledText = "";
            }
        }

        var userParts = new List<string>
        {
            $"Trigger: {trigger}",
            $"Screen size: {screenWidth}x{screenHeight}"
        };
        if (!string.IsNullOrWhiteSpace(contextSummary))
        {
            userParts.Add($"Context:\n{Truncate(contextSummary, MaxContextLen)}");
        }
        if (!string.IsNullOrWhiteSpace(recalledText))
        {
            userParts.Add($"History recall:\n{recalledText}");
        }

        var payloadObj = new
        {
            model = Config.Model,
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = string.Join("\n\n", userParts) },
                        new
                        {
                            type = "image_url",
                            image_url = new { url = $"data:image/png;base64,{Convert.ToBase64String(framePngBytes)}" }
                        }
                    }
                }
            },
            temperature = 0.0,
            max_tokens = MaxTokens,
            response_format = new { type = "json_object" }
        };

        var jsonBody = JsonSerializer.Serialize(payloadObj);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        request.Headers.UserAgent.ParseAdd($"COCFARM/{CoreConstants.Version}");
        if (!string.IsNullOrEmpty(Config.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.ApiKey);
        }

        HttpResponseMessage response;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Config.TimeoutSeconds));
            response = _transport is not null
                ? await _transport(request, timeoutCts.Token).ConfigureAwait(false)
                : await _ownedClient!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var safeErr = RedactSecret(ex.Message, Config.ApiKey);
            return new System2Decision(
                action: "noop",
                reason: Truncate($"VLM request failed: {safeErr}", MaxReasonLen),
                source: "error");
        }

        using (response)
        {
            var statusCode = (int)response.StatusCode;
            if (statusCode is >= 300 and <= 399)
            {
                return new System2Decision(
                    action: "noop",
                    reason: $"HTTP {statusCode} redirect refused from VLM",
                    source: "error");
            }
            if (!response.IsSuccessStatusCode)
            {
                return new System2Decision(
                    action: "noop",
                    reason: $"HTTP {statusCode} from VLM",
                    source: "error");
            }

            string rawResponse;
            try
            {
                rawResponse = await ReadBoundedAsync(response.Content, MaxResponseBytes, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var safeErr = RedactSecret(ex.Message, Config.ApiKey);
                return new System2Decision(
                    action: "noop",
                    reason: Truncate($"invalid VLM response: {safeErr}", MaxReasonLen),
                    source: "error");
            }

            System2Decision decision;
            try
            {
                decision = ParseDecision(rawResponse, screenWidth, screenHeight);
            }
            catch (Exception ex)
            {
                var safeErr = RedactSecret(ex.Message, Config.ApiKey);
                return new System2Decision(
                    action: "noop",
                    reason: Truncate($"invalid VLM response: {safeErr}", MaxReasonLen),
                    source: "error");
            }

            if (decision.Source == "system2")
            {
                StoreCache(cacheKey, now, decision);
            }
            return decision with { Reason = RedactSecret(decision.Reason, Config.ApiKey) };
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        _ownedClient?.Dispose();
    }

    private enum SlotState
    {
        Call,
        Cached,
        RateLimited
    }

    private (SlotState State, System2Decision? Decision) ReserveOrGetCached(string cacheKey, double now)
    {
        lock (_lock)
        {
            PruneUnlocked(now);
            if (Config.CooldownSeconds > 0.0)
            {
                if (_cache.TryGetValue(cacheKey, out var cachedNode)
                    && (now - cachedNode.Value.Timestamp) < Config.CooldownSeconds)
                {
                    _cacheOrder.Remove(cachedNode);
                    _cacheOrder.AddLast(cachedNode);
                    return (SlotState.Cached, cachedNode.Value.Decision with { Source = "cached" });
                }

                if (_lastByHash.TryGetValue(cacheKey, out var lastNode)
                    && (now - lastNode.Value.Timestamp) < Config.CooldownSeconds)
                {
                    return (SlotState.RateLimited, null);
                }
            }

            if (Config.MaxCallsPerHour <= 0 || _callTimes.Count >= Config.MaxCallsPerHour)
            {
                return (SlotState.RateLimited, null);
            }

            _callTimes.Enqueue(now);
            TouchLastHashUnlocked(cacheKey, now);
            return (SlotState.Call, null);
        }
    }

    private void StoreCache(string cacheKey, double now, System2Decision decision)
    {
        if (Config.CooldownSeconds <= 0.0)
        {
            return;
        }

        lock (_lock)
        {
            if (_cache.TryGetValue(cacheKey, out var existing))
            {
                _cacheOrder.Remove(existing);
            }
            var node = _cacheOrder.AddLast((cacheKey, now, decision));
            _cache[cacheKey] = node;
            PruneUnlocked(now);
        }
    }

    private void TouchLastHashUnlocked(string cacheKey, double now)
    {
        if (_lastByHash.TryGetValue(cacheKey, out var existing))
        {
            _hashOrder.Remove(existing);
        }
        var node = _hashOrder.AddLast((cacheKey, now));
        _lastByHash[cacheKey] = node;
        while (_hashOrder.Count > MaxCacheEntries && _hashOrder.First is { } oldest)
        {
            _hashOrder.RemoveFirst();
            _lastByHash.Remove(oldest.Value.Key);
        }
    }

    private void PruneUnlocked(double now)
    {
        while (_callTimes.Count > 0 && (now - _callTimes.Peek()) >= HourSeconds)
        {
            _callTimes.Dequeue();
        }

        var cutoff = Math.Max(Config.CooldownSeconds, 0.0);
        if (cutoff > 0.0)
        {
            // Sweep expired entries before LRU eviction so live entries are preserved.
            var hashNode = _hashOrder.First;
            while (hashNode is not null)
            {
                var next = hashNode.Next;
                if ((now - hashNode.Value.Timestamp) >= cutoff)
                {
                    _hashOrder.Remove(hashNode);
                    _lastByHash.Remove(hashNode.Value.Key);
                }
                hashNode = next;
            }

            var cacheNode = _cacheOrder.First;
            while (cacheNode is not null)
            {
                var next = cacheNode.Next;
                if ((now - cacheNode.Value.Timestamp) >= cutoff)
                {
                    _cacheOrder.Remove(cacheNode);
                    _cache.Remove(cacheNode.Value.Key);
                }
                cacheNode = next;
            }
        }

        while (_hashOrder.Count > MaxCacheEntries && _hashOrder.First is { } oldestHash)
        {
            _hashOrder.RemoveFirst();
            _lastByHash.Remove(oldestHash.Value.Key);
        }

        while (_cacheOrder.Count > MaxCacheEntries && _cacheOrder.First is { } oldestCache)
        {
            _cacheOrder.RemoveFirst();
            _cache.Remove(oldestCache.Value.Key);
        }
    }

    private static string MakeCacheKey(string trigger, string frameHash) =>
        $"{trigger}\n{frameHash}";

    private static string BuildWithPath(Uri uri, string newPath)
    {
        var builder = new UriBuilder(uri) { Path = newPath };
        return builder.Uri.AbsoluteUri;
    }

    public static System2Decision ParseDecision(string responseJson, int width, int height)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(responseJson) ? "{}" : responseJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("VLM response body must be a JSON object.");
        }

        var contentText = ExtractContentText(doc.RootElement);
        var decisionJson = ExtractJsonObjectText(contentText);

        using var decisionDoc = JsonDocument.Parse(decisionJson);
        var root = decisionDoc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("VLM JSON output must be an object.");
        }

        if (!root.TryGetProperty("action", out var actionProp)
            || actionProp.ValueKind != JsonValueKind.String
            || actionProp.GetString() is not { } action
            || !AllowedActions.Contains(action))
        {
            var bad = root.TryGetProperty("action", out var b) ? b.ToString() : "missing";
            return new System2Decision(
                action: "noop",
                reason: Truncate($"rejected unknown action: {bad}", MaxReasonLen),
                source: "error");
        }

        var reason = root.TryGetProperty("reason", out var reasonProp) && reasonProp.ValueKind != JsonValueKind.Null
            ? Truncate(reasonProp.ValueKind == JsonValueKind.String ? reasonProp.GetString() ?? "" : reasonProp.GetRawText(), MaxReasonLen)
            : "";
        var text = root.TryGetProperty("text", out var textProp) && textProp.ValueKind != JsonValueKind.Null
            ? Truncate(textProp.ValueKind == JsonValueKind.String ? textProp.GetString() ?? "" : textProp.GetRawText(), MaxTextLen)
            : "";

        var confidence = 0.0;
        if (root.TryGetProperty("confidence", out var confProp)
            && confProp.ValueKind == JsonValueKind.Number
            && confProp.TryGetDouble(out var parsedConf)
            && double.IsFinite(parsedConf))
        {
            confidence = Math.Clamp(parsedConf, 0.0, 1.0);
        }

        var hasX = root.TryGetProperty("x", out var xProp) && xProp.ValueKind != JsonValueKind.Null;
        var hasY = root.TryGetProperty("y", out var yProp) && yProp.ValueKind != JsonValueKind.Null;
        int? x = null;
        int? y = null;

        if (action == "tap")
        {
            x = hasX ? ParseCoord(xProp, width) : null;
            y = hasY ? ParseCoord(yProp, height) : null;
            if (x is null || y is null)
            {
                return new System2Decision(
                    action: "noop",
                    reason: "rejected out-of-bounds or invalid tap coordinates",
                    source: "error");
            }
        }
        else if (action == "dismiss" && (hasX || hasY))
        {
            x = hasX ? ParseCoord(xProp, width) : null;
            y = hasY ? ParseCoord(yProp, height) : null;
            if (x is null || y is null)
            {
                return new System2Decision(
                    action: "noop",
                    reason: "rejected out-of-bounds or invalid dismiss coordinates",
                    source: "error");
            }
        }

        return new System2Decision(
            action: action,
            reason: reason,
            x: x,
            y: y,
            text: text,
            confidence: confidence,
            source: "system2");
    }

    private static string ExtractContentText(JsonElement response)
    {
        if (!response.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            throw new FormatException("Missing choices in VLM response.");
        }
        var first = choices[0];
        if (first.ValueKind != JsonValueKind.Object
            || !first.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content))
        {
            throw new FormatException("Missing message content in VLM response.");
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? "";
        }
        if (content.ValueKind == JsonValueKind.Array)
        {
            var chunks = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("text", out var t)
                    && t.ValueKind == JsonValueKind.String)
                {
                    chunks.Add(t.GetString() ?? "");
                }
            }
            if (chunks.Count > 0)
            {
                return string.Join('\n', chunks);
            }
        }
        throw new FormatException("Missing text content in VLM response.");
    }

    private static string ExtractJsonObjectText(string text)
    {
        var cleaned = ThinkBlockRegex().Replace(text, "").Trim();
        var fenceMatch = CodeFenceRegex().Match(cleaned);
        if (fenceMatch.Success)
        {
            cleaned = fenceMatch.Groups[1].Value.Trim();
        }
        try
        {
            using var _ = JsonDocument.Parse(cleaned);
            return cleaned;
        }
        catch (JsonException)
        {
            var start = cleaned.IndexOf('{');
            if (start < 0)
            {
                throw;
            }
            var end = cleaned.LastIndexOf('}');
            if (end <= start)
            {
                throw;
            }
            return cleaned[start..(end + 1)];
        }
    }

    private static int? ParseCoord(JsonElement element, int upper)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var val) || !double.IsFinite(val))
        {
            return null;
        }
        var coord = (int)Math.Round(val);
        return coord >= 0 && coord < upper ? coord : null;
    }

    private static async Task<string> ReadBoundedAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var contentLength = content.Headers.ContentLength;
        if (contentLength.HasValue && contentLength.Value > maxBytes)
        {
            throw new InvalidOperationException("VLM response exceeded maximum allowed size.");
        }

        var initialCapacity = contentLength is > 0
            ? (int)Math.Min(contentLength.Value, 65_536)
            : 0;

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = initialCapacity > 0 ? new MemoryStream(initialCapacity) : new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, 8192), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                if (ms.Length + read > maxBytes)
                {
                    throw new InvalidOperationException("VLM response exceeded maximum allowed size.");
                }
                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return ms.TryGetBuffer(out var seg)
            ? Encoding.UTF8.GetString(seg.AsSpan())
            : Encoding.UTF8.GetString(ms.ToArray());
    }

    private static bool AppendEventLine(StringBuilder sb, HistoryEvent ev, Span<char> numBuf)
    {
        var hasPart = false;
        if (ev.Ts > 0.0)
        {
            sb.Append("ts=");
            if (ev.Ts.TryFormat(numBuf, out var written, "F0", CultureInfo.InvariantCulture))
            {
                sb.Append(numBuf[..written]);
            }
            else
            {
                sb.Append(ev.Ts.ToString("F0", CultureInfo.InvariantCulture));
            }
            hasPart = true;
        }
        if (!string.IsNullOrEmpty(ev.Kind))
        {
            if (hasPart) sb.Append(", ");
            sb.Append("kind=");
            RollingContext.AppendCleanInline(sb, ev.Kind, 120);
            hasPart = true;
        }
        if (!string.IsNullOrEmpty(ev.Screen))
        {
            if (hasPart) sb.Append(", ");
            sb.Append("screen=");
            RollingContext.AppendCleanInline(sb, ev.Screen, 120);
            hasPart = true;
        }
        if (!string.IsNullOrEmpty(ev.Message))
        {
            if (hasPart) sb.Append(", ");
            sb.Append("message=");
            RollingContext.AppendCleanInline(sb, ev.Message, 120);
            hasPart = true;
        }
        return hasPart;
    }

    private static string Truncate(string value, int limit)
    {
        var clean = RollingContext.CleanInline(value);
        if (clean.Length <= limit)
        {
            return clean;
        }
        return string.Concat(clean.AsSpan(0, Math.Max(0, limit - 3)), "...");
    }

    private static double MonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlockRegex();

    [GeneratedRegex(@"^\s*```(?:json)?\s*(.*?)\s*```\s*$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex CodeFenceRegex();
}
