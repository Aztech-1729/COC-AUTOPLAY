using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CocAutoplay.Core;

public sealed class RestClientException(string message) : Exception(message);

/// <summary>
/// Hardened HTTP client for COCFARM's local Agent REST API.
/// Enforces loopback-only URLs unless <c>COCFARM_MCP_ALLOW_REMOTE=1</c>, disables redirects,
/// rejects CR/LF tokens, and redacts raw/URL-encoded tokens from all error output.
/// </summary>
public sealed class McpRestClient : IDisposable
{
    public const string DefaultWebUrl = "http://127.0.0.1:8080";
    public const string EnvWebUrl = "COCFARM_WEB_URL";
    public const string EnvWebToken = "COCFARM_WEB_TOKEN";
    public const string EnvAllowRemote = "COCFARM_MCP_ALLOW_REMOTE";
    public const int MaxResponseBytes = 2 * 1024 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly string _token;
    private readonly HttpClient? _ownedClient;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _transport;
    private readonly TimeSpan _timeout;
    private bool _disposed;

    public string BaseUrl { get; }
    public bool IsLoopback { get; }
    public bool HasToken => _token.Length > 0;

    public McpRestClient(
        string baseUrl = DefaultWebUrl,
        string token = "",
        bool allowRemote = false,
        TimeSpan? timeout = null,
        HttpMessageHandler? handler = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? transport = null)
    {
        var rawToken = token ?? "";
        if (rawToken.Contains('\r') || rawToken.Contains('\n'))
        {
            throw new ArgumentException($"{EnvWebToken} must not contain newlines.", nameof(token));
        }

        var effectiveTimeout = timeout ?? DefaultTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "timeout must be positive.");
        }

        (BaseUrl, IsLoopback) = ValidateBaseUrl(baseUrl, allowRemote);
        _token = rawToken.Trim();
        _timeout = effectiveTimeout;
        _transport = transport;

        if (transport is null)
        {
            var effectiveHandler = handler ?? CreateHttpHandler(IsLoopback);
            _ownedClient = new HttpClient(effectiveHandler, disposeHandler: handler is null)
            {
                Timeout = effectiveTimeout
            };
        }
    }

    public static McpRestClient FromEnvironment(IReadOnlyDictionary<string, string?>? env = null)
    {
        string Get(string key) =>
            env is not null
                ? (env.TryGetValue(key, out var val) ? val ?? "" : "")
                : (Environment.GetEnvironmentVariable(key) ?? "");

        var url = Get(EnvWebUrl);
        if (string.IsNullOrEmpty(url))
        {
            url = DefaultWebUrl;
        }
        var token = Get(EnvWebToken);
        var allowRemote = Get(EnvAllowRemote).Trim() == "1";
        return new McpRestClient(url, token, allowRemote);
    }

    public static HttpClientHandler CreateHttpHandler(bool isLoopback) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = !isLoopback
    };

    public static bool IsLoopbackHost(string? hostname) =>
        System2Advisor.IsLoopbackHost(hostname);

    public static (string NormalizedBaseUrl, bool IsLoopback) ValidateBaseUrl(string url, bool allowRemote = false)
    {
        var cleaned = (url ?? "").Trim().TrimEnd('/');
        if (cleaned.Length == 0)
        {
            throw new ArgumentException($"{EnvWebUrl} must not be empty.", nameof(url));
        }
        if (cleaned.Any(ch => char.IsWhiteSpace(ch) || ch < 0x20))
        {
            throw new ArgumentException($"{EnvWebUrl} must not contain whitespace or control characters.", nameof(url));
        }
        if (!Uri.TryCreate(cleaned, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException($"{EnvWebUrl} must be a valid URL.", nameof(url));
        }
        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{EnvWebUrl} scheme must be http or https.", nameof(url));
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException($"{EnvWebUrl} must not contain embedded credentials.", nameof(url));
        }
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException($"{EnvWebUrl} must not contain a query string or fragment.", nameof(url));
        }
        if (string.IsNullOrEmpty(uri.Host))
        {
            throw new ArgumentException($"{EnvWebUrl} must include a hostname.", nameof(url));
        }

        var loopback = IsLoopbackHost(uri.Host);
        if (!loopback && !allowRemote)
        {
            throw new ArgumentException(
                $"Refusing non-loopback {EnvWebUrl} host '{uri.Host}'; set {EnvAllowRemote}=1 to allow remote URLs.",
                nameof(url));
        }
        return (cleaned, loopback);
    }

    public static string RedactToken(string? text, string? token)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var output = text;
        if (!string.IsNullOrEmpty(token))
        {
            output = output.Replace(token, "[REDACTED]", StringComparison.Ordinal);
            var encoded = Uri.EscapeDataString(token);
            if (encoded.Length > 0 && !string.Equals(encoded, token, StringComparison.Ordinal))
            {
                output = output.Replace(encoded, "[REDACTED]", StringComparison.Ordinal);
            }
        }
        return output;
    }

    public string Redact(string? text) => RedactToken(text, _token);

    public async Task<JsonNode?> RequestAsync(
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string>? query = null,
        JsonNode? body = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
        {
            throw new RestClientException("API path must be a single-slash relative path.");
        }
        if (path.Contains('\r') || path.Contains('\n') || path.Contains('\\'))
        {
            throw new RestClientException("API path contains invalid characters.");
        }

        var url = BaseUrl + path;
        if (query is { Count: > 0 })
        {
            var qs = string.Join('&', query.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
            url = $"{url}?{qs}";
        }

        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.ParseAdd("application/json");
        if (_token.Length > 0)
        {
            request.Headers.TryAddWithoutValidation("X-API-Key", _token);
        }
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timeout);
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
            throw new RestClientException($"Request failed: {Redact(ex.Message)}");
        }

        using (response)
        {
            var code = (int)response.StatusCode;
            if (code is >= 300 and <= 399)
            {
                throw new RestClientException($"Refusing HTTP redirect ({code})");
            }

            string rawText;
            try
            {
                rawText = await ReadBoundedAsync(response.Content, MaxResponseBytes, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new RestClientException(Redact(ex.Message));
            }

            if (!response.IsSuccessStatusCode)
            {
                var detail = ExtractErrorDetail(rawText, response.ReasonPhrase ?? "request error");
                throw new RestClientException($"HTTP {code}: {Redact(detail)}");
            }

            try
            {
                return JsonNode.Parse(rawText);
            }
            catch (JsonException)
            {
                throw new RestClientException("Invalid JSON response from COCFARM API.");
            }
        }
    }

    public override string ToString() =>
        $"McpRestClient(BaseUrl={BaseUrl}, Token={(HasToken ? "(set)" : "(unset)")})";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _ownedClient?.Dispose();
    }

    private static string ExtractErrorDetail(string raw, string fallback)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return fallback;
        }
        try
        {
            var node = JsonNode.Parse(trimmed) as JsonObject;
            if (node is not null)
            {
                var err = node["error"]?.ToString() ?? node["message"]?.ToString();
                if (!string.IsNullOrEmpty(err))
                {
                    return err.Length > 400 ? err[..400] : err;
                }
            }
        }
        catch (JsonException)
        {
        }
        return trimmed.Length > 400 ? trimmed[..400] : trimmed;
    }

    private static async Task<string> ReadBoundedAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            if (ms.Length + read > maxBytes)
            {
                throw new RestClientException("Response exceeded maximum allowed size.");
            }
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

/// <summary>
/// Pure JSON-RPC 2.0 stdio MCP server mirroring <c>farmbot/mcp_server.py</c>.
/// Exposes <c>cocfarm_status</c>, <c>cocfarm_list_profiles</c>, <c>cocfarm_recent_logs</c>,
/// <c>cocfarm_pause_farm</c>, <c>cocfarm_resume_farm</c>, and <c>cocfarm_recall_history</c>.
/// </summary>
public sealed class McpServer
{
    public const string JsonRpcVersion = "2.0";
    public const string ProtocolVersion = "2024-11-05";
    public const string EnvHistoryDb = "COCFARM_HISTORY_DB";

    public const int ErrParse = -32700;
    public const int ErrInvalidRequest = -32600;
    public const int ErrMethodNotFound = -32601;
    public const int ErrInvalidParams = -32602;
    public const int ErrInternal = -32603;

    public const int MaxStdioLineBytes = 1_000_000;
    public const int MaxLogLines = 500;
    public const int MaxHistoryLimit = 200;
    public const int MaxQueryLen = 200;
    public const int MaxKindLen = 64;
    public const int MaxTimeLen = 64;

    private static readonly HashSet<string> ToolNames = new(StringComparer.Ordinal)
    {
        "cocfarm_status",
        "cocfarm_list_profiles",
        "cocfarm_recent_logs",
        "cocfarm_pause_farm",
        "cocfarm_resume_farm",
        "cocfarm_recall_history"
    };

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private readonly McpRestClient? _client;
    private readonly string? _historyDbPath;
    private readonly IReadOnlyDictionary<string, string?>? _envOverride;

    public McpServer(
        McpRestClient? client = null,
        string? historyDbPath = null,
        IReadOnlyDictionary<string, string?>? envOverride = null)
    {
        _client = client;
        _historyDbPath = historyDbPath;
        _envOverride = envOverride;
    }

    public Task<JsonObject?> HandleMessageAsync(
        JsonElement message,
        CancellationToken cancellationToken = default)
    {
        if (message.ValueKind != JsonValueKind.Object)
        {
            return Task.FromResult<JsonObject?>(RpcError(null, ErrInvalidRequest, "Invalid Request: expected JSON object"));
        }

        var hasId = message.TryGetProperty("id", out var idElem);
        JsonNode? msgId = null;
        if (hasId)
        {
            if (idElem.ValueKind is JsonValueKind.String)
            {
                msgId = JsonValue.Create(idElem.GetString());
            }
            else if (idElem.ValueKind is JsonValueKind.Number && idElem.TryGetInt64(out var idNum))
            {
                msgId = JsonValue.Create(idNum);
            }
            else if (idElem.ValueKind is JsonValueKind.Null)
            {
                msgId = null;
            }
            else
            {
                return Task.FromResult<JsonObject?>(RpcError(null, ErrInvalidRequest, "Invalid Request: bad id"));
            }
        }

        if (!message.TryGetProperty("jsonrpc", out var verElem)
            || verElem.ValueKind != JsonValueKind.String
            || verElem.GetString() != JsonRpcVersion)
        {
            return Task.FromResult<JsonObject?>(RpcError(msgId, ErrInvalidRequest, "Invalid Request: jsonrpc must be '2.0'"));
        }

        if (!message.TryGetProperty("method", out var methodElem)
            || methodElem.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(methodElem.GetString()))
        {
            return Task.FromResult<JsonObject?>(RpcError(msgId, ErrInvalidRequest, "Invalid Request: method must be a string"));
        }

        var method = methodElem.GetString()!;
        JsonElement? paramsElem = null;
        if (message.TryGetProperty("params", out var rawParams) && rawParams.ValueKind != JsonValueKind.Null)
        {
            if (rawParams.ValueKind != JsonValueKind.Object)
            {
                return Task.FromResult<JsonObject?>(!hasId ? null : RpcError(msgId, ErrInvalidParams, "params must be an object"));
            }
            paramsElem = rawParams;
        }

        if (method == "notifications/initialized" || !hasId)
        {
            return Task.FromResult<JsonObject?>(null);
        }

        return DispatchAsync(msgId, method, paramsElem, cancellationToken);
    }

    public async Task<string?> HandleRawMessageAsync(
        string rawJson,
        CancellationToken cancellationToken = default)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
        }
        catch (JsonException)
        {
            return RpcError(null, ErrParse, "Parse error: invalid JSON").ToJsonString();
        }

        using (doc)
        {
            var response = await HandleMessageAsync(doc.RootElement, cancellationToken).ConfigureAwait(false);
            return response?.ToJsonString();
        }
    }

    public async Task ServeStdioAsync(
        TextReader? input = null,
        TextWriter? output = null,
        CancellationToken cancellationToken = default)
    {
        var reader = input ?? Console.In;
        var writer = output ?? Console.Out;

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (Encoding.UTF8.GetByteCount(line) > MaxStdioLineBytes)
            {
                var err = RpcError(null, ErrInvalidRequest, "Request line exceeded maximum size");
                await writer.WriteLineAsync(err.ToJsonString()).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var response = await HandleRawMessageAsync(line, cancellationToken).ConfigureAwait(false);
            if (response is not null)
            {
                await writer.WriteLineAsync(response).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static JsonArray BuildToolDefinitions() =>
    [
        ToolDef("cocfarm_status", "Read live farm status, state, loot tiles, and builders from GET /api/v1/status.",
            new JsonObject
            {
                ["farm"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["description"] = "Optional farm ID to filter status output." }
            }),
        ToolDef("cocfarm_list_profiles", "List saved account profiles and the active profile via GET /api/v1/profiles.",
            new JsonObject
            {
                ["farm"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 1, ["description"] = "Farm ID (default 1)." }
            }),
        ToolDef("cocfarm_recent_logs", "Read redacted recent log lines from GET /api/v1/logs.",
            new JsonObject
            {
                ["farm"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 1, ["description"] = "Farm ID (default 1)." },
                ["lines"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxLogLines, ["default"] = 80, ["description"] = "Number of recent lines." }
            }),
        ToolDef("cocfarm_pause_farm", "Pause a running farm after its current action via POST /api/v1/control/{farm}/pause.",
            new JsonObject
            {
                ["farm"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["description"] = "Farm ID to pause." }
            },
            required: ["farm"]),
        ToolDef("cocfarm_resume_farm", "Resume a paused farm via POST /api/v1/control/{farm}/resume.",
            new JsonObject
            {
                ["farm"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["description"] = "Farm ID to resume." }
            },
            required: ["farm"]),
        ToolDef("cocfarm_recall_history", "Recall archived farm events from COCFARM_HISTORY_DB via HistoryStore.",
            new JsonObject
            {
                ["query"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaxQueryLen },
                ["farm"] = new JsonObject { ["type"] = new JsonArray("string", "integer") },
                ["kind"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaxKindLen },
                ["since"] = new JsonObject { ["type"] = new JsonArray("number", "string") },
                ["until"] = new JsonObject { ["type"] = new JsonArray("number", "string") },
                ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxHistoryLimit, ["default"] = 20 }
            })
    ];

    private async Task<JsonObject?> DispatchAsync(
        JsonNode? msgId,
        string method,
        JsonElement? paramsElem,
        CancellationToken cancellationToken)
    {
        try
        {
            return method switch
            {
                "initialize" => RpcResult(msgId, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "cocfarm-mcp",
                        ["version"] = CoreConstants.Version
                    }
                }),
                "ping" => RpcResult(msgId, new JsonObject()),
                "tools/list" => RpcResult(msgId, new JsonObject { ["tools"] = BuildToolDefinitions() }),
                "tools/call" => await HandleToolCallAsync(msgId, paramsElem, cancellationToken).ConfigureAwait(false),
                _ => RpcError(msgId, ErrMethodNotFound, $"Method not found: {method}")
            };
        }
        catch
        {
            return RpcError(msgId, ErrInternal, "Internal server error");
        }
    }

    private async Task<JsonObject> HandleToolCallAsync(
        JsonNode? msgId,
        JsonElement? paramsElem,
        CancellationToken cancellationToken)
    {
        if (paramsElem is null)
        {
            return RpcError(msgId, ErrInvalidParams, "Tool 'name' must be a non-empty string");
        }
        var p = paramsElem.Value;
        if (!p.TryGetProperty("name", out var nameElem)
            || nameElem.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(nameElem.GetString()))
        {
            return RpcError(msgId, ErrInvalidParams, "Tool 'name' must be a non-empty string");
        }

        var toolName = nameElem.GetString()!;
        JsonElement argsElem;
        if (p.TryGetProperty("arguments", out var rawArgs) && rawArgs.ValueKind != JsonValueKind.Null)
        {
            if (rawArgs.ValueKind != JsonValueKind.Object)
            {
                return RpcError(msgId, ErrInvalidParams, "Tool 'arguments' must be an object");
            }
            argsElem = rawArgs;
        }
        else
        {
            using var emptyDoc = JsonDocument.Parse("{}");
            argsElem = emptyDoc.RootElement.Clone();
        }

        if (!ToolNames.Contains(toolName))
        {
            return RpcError(msgId, ErrInvalidParams, $"Unknown tool: {toolName}");
        }

        var result = toolName == "cocfarm_recall_history"
            ? CallRecallHistory(argsElem)
            : await CallRestToolAsync(toolName, argsElem, cancellationToken).ConfigureAwait(false);
        return RpcResult(msgId, result);
    }

    private async Task<JsonObject> CallRestToolAsync(
        string name,
        JsonElement args,
        CancellationToken cancellationToken)
    {
        var envToken = GetEnv(McpRestClient.EnvWebToken).Trim();
        McpRestClient? owned = null;
        McpRestClient active;
        try
        {
            if (_client is not null)
            {
                active = _client;
            }
            else
            {
                owned = McpRestClient.FromEnvironment(_envOverride);
                active = owned;
            }
        }
        catch (Exception ex)
        {
            return ToolError(ex.Message, envToken);
        }

        using (owned)
        {
            try
            {
                JsonNode? data;
                switch (name)
                {
                    case "cocfarm_status":
                    {
                        CheckAllowedKeys(args, "farm");
                        var farm = OptionalInt(args, "farm", 1);
                        data = await active.RequestAsync(HttpMethod.Get, "/api/v1/status", cancellationToken: cancellationToken)
                            .ConfigureAwait(false);
                        if (data is JsonObject obj && obj["ok"]?.GetValue<bool>() == false)
                        {
                            return ToolError(obj["error"]?.ToString() ?? "API reported failure", active.Redact);
                        }
                        if (farm.HasValue)
                        {
                            if (data is not JsonObject statusObj)
                            {
                                return ToolError("Unexpected status payload format", active.Redact);
                            }
                            data = FilterStatusForFarm(statusObj, farm.Value);
                        }
                        return ToolOk(data, active.Redact);
                    }
                    case "cocfarm_list_profiles":
                    {
                        CheckAllowedKeys(args, "farm");
                        var farm = RequireInt(args, "farm", 1, 1);
                        data = await active.RequestAsync(
                            HttpMethod.Get,
                            "/api/v1/profiles",
                            new Dictionary<string, string> { ["farm"] = farm.ToString(CultureInfo.InvariantCulture) },
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    case "cocfarm_recent_logs":
                    {
                        CheckAllowedKeys(args, "farm", "lines");
                        var farm = RequireInt(args, "farm", 1, 1);
                        var lines = RequireInt(args, "lines", 80, 1, MaxLogLines);
                        data = await active.RequestAsync(
                            HttpMethod.Get,
                            "/api/v1/logs",
                            new Dictionary<string, string>
                            {
                                ["farm"] = farm.ToString(CultureInfo.InvariantCulture),
                                ["lines"] = lines.ToString(CultureInfo.InvariantCulture)
                            },
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    case "cocfarm_pause_farm":
                    {
                        CheckAllowedKeys(args, "farm");
                        var farm = RequireInt(args, "farm", null, 1);
                        data = await active.RequestAsync(
                            HttpMethod.Post,
                            $"/api/v1/control/{farm}/pause",
                            body: new JsonObject(),
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    case "cocfarm_resume_farm":
                    {
                        CheckAllowedKeys(args, "farm");
                        var farm = RequireInt(args, "farm", null, 1);
                        data = await active.RequestAsync(
                            HttpMethod.Post,
                            $"/api/v1/control/{farm}/resume",
                            body: new JsonObject(),
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    default:
                        return ToolError($"Unknown tool: {name}", active.Redact);
                }

                if (data is JsonObject resObj && resObj["ok"]?.GetValue<bool>() == false)
                {
                    return ToolError(resObj["error"]?.ToString() ?? "API reported failure", active.Redact);
                }
                return ToolOk(data, active.Redact);
            }
            catch (Exception ex) when (ex is ArgumentException or RestClientException)
            {
                return ToolError(ex.Message, active.Redact);
            }
        }
    }

    private JsonObject CallRecallHistory(JsonElement args)
    {
        var token = GetEnv(McpRestClient.EnvWebToken).Trim();
        string? query;
        string? farm;
        string? kind;
        double? since;
        double? until;
        int limit;

        try
        {
            CheckAllowedKeys(args, "query", "farm", "kind", "since", "until", "limit");
            query = OptionalString(args, "query", MaxQueryLen);
            farm = OptionalFarmLabel(args, "farm");
            kind = OptionalString(args, "kind", MaxKindLen);
            since = OptionalTimestamp(args, "since");
            until = OptionalTimestamp(args, "until");
            limit = RequireInt(args, "limit", 20, 1, MaxHistoryLimit);
        }
        catch (ArgumentException ex)
        {
            return ToolError(ex.Message, token);
        }

        var rawDb = (_historyDbPath ?? GetEnv(EnvHistoryDb)).Trim();
        if (rawDb.Length == 0)
        {
            return ToolError($"{EnvHistoryDb} is not configured", token);
        }
        if (rawDb.Contains('\0'))
        {
            return ToolError($"{EnvHistoryDb} contains an invalid path", token);
        }
        if (!File.Exists(rawDb))
        {
            return ToolError($"History database not found: {rawDb}", token);
        }

        try
        {
            using var store = new HistoryStore(rawDb);
            var events = store.RecallHistory(query, farm, kind, since, until, limit);
            var arr = new JsonArray();
            foreach (var ev in events)
            {
                var metaObj = new JsonObject();
                foreach (var kv in ev.EffectiveMeta)
                {
                    metaObj[kv.Key] = kv.Value is null ? null : JsonSerializer.SerializeToNode(kv.Value);
                }
                arr.Add(new JsonObject
                {
                    ["id"] = ev.Id,
                    ["ts"] = ev.Ts,
                    ["farm"] = ev.Farm,
                    ["account"] = ev.Account,
                    ["kind"] = ev.Kind,
                    ["screen"] = ev.Screen,
                    ["message"] = ev.Message,
                    ["meta"] = metaObj,
                    ["frame_path"] = ev.FramePath
                });
            }

            var payload = new JsonObject
            {
                ["ok"] = true,
                ["count"] = events.Count,
                ["events"] = arr
            };
            return ToolOk(payload, s => RedactAll(s, token));
        }
        catch (Exception ex)
        {
            return ToolError($"History recall failed: {ex.Message}", token);
        }
    }

    private string RedactAll(string text, string envToken)
    {
        var output = McpRestClient.RedactToken(text, envToken);
        return _client is not null ? _client.Redact(output) : output;
    }

    private string GetEnv(string key) =>
        _envOverride is not null
            ? (_envOverride.TryGetValue(key, out var val) ? val ?? "" : "")
            : (Environment.GetEnvironmentVariable(key) ?? "");

    private static JsonObject FilterStatusForFarm(JsonObject data, int farm)
    {
        JsonObject? farmEntry = null;
        if (data["farms"] is JsonArray farms)
        {
            foreach (var item in farms)
            {
                if (item is JsonObject fo && fo["farm"] is JsonValue fv && fv.TryGetValue<int>(out var id) && id == farm)
                {
                    farmEntry = fo.DeepClone().AsObject();
                    break;
                }
            }
        }

        JsonNode? details = null;
        if (data["farm_details"] is JsonObject detailsMap
            && detailsMap[farm.ToString(CultureInfo.InvariantCulture)] is { } dNode)
        {
            details = dNode.DeepClone();
        }

        if (farmEntry is null && details is null)
        {
            throw new RestClientException($"Farm {farm} not found in status response");
        }

        var result = new JsonObject
        {
            ["version"] = data["version"]?.DeepClone(),
            ["updated"] = data["updated"]?.DeepClone(),
            ["farm"] = farmEntry,
            ["details"] = details,
            ["builders"] = data["builders"]?.DeepClone() ?? new JsonArray()
        };
        foreach (var extra in new[] { "tactical_onnx", "autotrain" })
        {
            if (data.ContainsKey(extra))
            {
                result[extra] = data[extra]?.DeepClone();
            }
        }
        return result;
    }

    private static void CheckAllowedKeys(JsonElement args, params string[] allowed)
    {
        var allowedSet = new HashSet<string>(allowed, StringComparer.Ordinal);
        var extras = new List<string>();
        foreach (var prop in args.EnumerateObject())
        {
            if (!allowedSet.Contains(prop.Name))
            {
                extras.Add(prop.Name);
            }
        }
        if (extras.Count > 0)
        {
            extras.Sort(StringComparer.Ordinal);
            throw new ArgumentException($"Unexpected argument(s): {string.Join(", ", extras)}");
        }
    }

    private static int RequireInt(JsonElement args, string key, int? defaultValue, int minimum, int? maximum = null)
    {
        int value;
        if (!args.TryGetProperty(key, out var elem))
        {
            if (!defaultValue.HasValue)
            {
                throw new ArgumentException($"'{key}' is required");
            }
            value = defaultValue.Value;
        }
        else if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetInt32(out value))
        {
            throw new ArgumentException($"'{key}' must be an integer");
        }

        if (value < minimum)
        {
            throw new ArgumentException($"'{key}' must be >= {minimum}");
        }
        if (maximum.HasValue && value > maximum.Value)
        {
            throw new ArgumentException($"'{key}' must be <= {maximum.Value}");
        }
        return value;
    }

    private static int? OptionalInt(JsonElement args, string key, int minimum)
    {
        if (!args.TryGetProperty(key, out var elem) || elem.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        return RequireInt(args, key, null, minimum);
    }

    private static string? OptionalString(JsonElement args, string key, int maxLen)
    {
        if (!args.TryGetProperty(key, out var elem) || elem.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (elem.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"'{key}' must be a string");
        }
        var trimmed = (elem.GetString() ?? "").Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException($"'{key}' must not be empty");
        }
        if (trimmed.Length > maxLen)
        {
            throw new ArgumentException($"'{key}' must be at most {maxLen} characters");
        }
        return trimmed;
    }

    private static string? OptionalFarmLabel(JsonElement args, string key)
    {
        if (!args.TryGetProperty(key, out var elem) || elem.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out var id))
        {
            if (id < 1)
            {
                throw new ArgumentException($"'{key}' must be >= 1");
            }
            return id.ToString(CultureInfo.InvariantCulture);
        }
        if (elem.ValueKind == JsonValueKind.String)
        {
            var trimmed = (elem.GetString() ?? "").Trim();
            if (trimmed.Length == 0 || trimmed.Length > MaxKindLen)
            {
                throw new ArgumentException($"'{key}' must be a non-empty string up to {MaxKindLen} characters");
            }
            return trimmed;
        }
        throw new ArgumentException($"'{key}' must be a string or positive integer");
    }

    private static double? OptionalTimestamp(JsonElement args, string key)
    {
        if (!args.TryGetProperty(key, out var elem) || elem.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetDouble(out var num) && double.IsFinite(num))
        {
            return num;
        }
        if (elem.ValueKind == JsonValueKind.String)
        {
            var trimmed = (elem.GetString() ?? "").Trim();
            if (trimmed.Length == 0 || trimmed.Length > MaxTimeLen)
            {
                throw new ArgumentException($"'{key}' must be a non-empty string up to {MaxTimeLen} characters");
            }
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && double.IsFinite(parsed))
            {
                return parsed;
            }
            if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
            {
                return dto.ToUnixTimeMilliseconds() / 1000.0;
            }
            throw new ArgumentException($"'{key}' must be a Unix timestamp or valid ISO 8601 string");
        }
        throw new ArgumentException($"'{key}' must be a Unix timestamp or ISO 8601 string");
    }

    private static JsonObject ToolDef(
        string name,
        string description,
        JsonObject properties,
        string[]? required = null)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false
        };
        if (required is { Length: > 0 })
        {
            schema["required"] = new JsonArray(required.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray());
        }
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema
        };
    }

    private static JsonObject RpcResult(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = JsonRpcVersion,
        ["id"] = id?.DeepClone(),
        ["result"] = result
    };

    private static JsonObject RpcError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = JsonRpcVersion,
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };

    private static JsonObject ToolOk(JsonNode? payload, Func<string, string> redact)
    {
        var json = payload is null ? "null" : payload.ToJsonString(PrettyJson);
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = redact(json) }
            },
            ["isError"] = false
        };
    }

    private static JsonObject ToolError(string message, string token) =>
        ToolError(message, s => McpRestClient.RedactToken(s, token));

    private static JsonObject ToolError(string message, Func<string, string> redact) => new()
    {
        ["content"] = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = redact(message) }
        },
        ["isError"] = true
    };
}
