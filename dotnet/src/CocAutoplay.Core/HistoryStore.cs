using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CocAutoplay.Core;

/// <summary>
/// Thread-safe bounded ring buffer holding the most recent bot events.
/// Matches <c>farmbot/history_store.py:RollingContext</c>.
/// </summary>
public sealed class RollingContext
{
    private const int MaxCompactMessage = 200;

    private readonly Lock _lock = new();
    private readonly Queue<HistoryEvent> _events;

    public int MaxLen { get; }

    public RollingContext(int maxLen = CoreConstants.DefaultRollingLength)
    {
        if (maxLen < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLen), "maxLen must be non-negative.");
        }
        MaxLen = maxLen;
        _events = new Queue<HistoryEvent>(Math.Min(maxLen, 64));
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _events.Count;
            }
        }
    }

    public void Push(HistoryEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        if (MaxLen == 0)
        {
            return;
        }
        var copy = ev.CloneWithMetaCopy();
        lock (_lock)
        {
            while (_events.Count >= MaxLen)
            {
                _events.Dequeue();
            }
            _events.Enqueue(copy);
        }
    }

    public IReadOnlyList<HistoryEvent> Snapshot(int? limit = null)
    {
        lock (_lock)
        {
            if (limit is <= 0)
            {
                return [];
            }
            if (limit is null || limit.Value >= _events.Count)
            {
                return _events.Select(e => e.CloneWithMetaCopy()).ToArray();
            }
            var skip = _events.Count - limit.Value;
            return _events.Skip(skip).Select(e => e.CloneWithMetaCopy()).ToArray();
        }
    }

    public string FormatCompact(int? limit = null)
    {
        var rows = Snapshot(limit);
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < rows.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }
            var row = rows[i];
            sb.Append('[').Append(FormatTs(row.Ts)).Append(']');

            var farm = CleanInline(row.Farm);
            var account = CleanInline(row.Account);
            if (farm.Length > 0 && account.Length > 0)
            {
                sb.Append(' ').Append(farm).Append('/').Append(account);
            }
            else if (farm.Length > 0 || account.Length > 0)
            {
                sb.Append(' ').Append(farm.Length > 0 ? farm : account);
            }

            var kind = CleanInline(row.Kind);
            sb.Append(' ').Append(kind.Length > 0 ? kind : "event");

            var screen = CleanInline(row.Screen);
            if (screen.Length > 0)
            {
                sb.Append(" @").Append(screen);
            }

            var msg = CleanInline(row.Message, MaxCompactMessage);
            if (msg.Length > 0)
            {
                sb.Append(": ").Append(msg);
            }
        }
        return sb.ToString();
    }

    public void Clear()
    {
        lock (_lock)
        {
            _events.Clear();
        }
    }

    private static string FormatTs(double ts)
    {
        try
        {
            if (!double.IsFinite(ts))
            {
                return "--:--:--";
            }
            return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(ts * 1000.0))
                .UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return "--:--:--";
        }
    }

    internal static string CleanInline(string? text, int? maxLen = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var collapsed = string.Join(' ', parts);
        if (maxLen.HasValue && collapsed.Length > maxLen.Value)
        {
            return string.Concat(collapsed.AsSpan(0, Math.Max(0, maxLen.Value - 3)), "...");
        }
        return collapsed;
    }
}

/// <summary>
/// Thread-safe SQLite WAL-mode store sharing the exact <c>events</c> and <c>battles</c>
/// schema with Python's <c>farmbot/history_store.py</c>.
/// </summary>
public sealed class HistoryStore : IDisposable
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 1000;
    private const double SecondsPerDay = 86400.0;
    private const int BusyTimeoutMs = 5000;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            ts REAL NOT NULL,
            farm TEXT NOT NULL DEFAULT '',
            account TEXT NOT NULL DEFAULT '',
            kind TEXT NOT NULL DEFAULT 'event',
            screen TEXT NOT NULL DEFAULT '',
            message TEXT NOT NULL DEFAULT '',
            meta TEXT NOT NULL DEFAULT '{}',
            frame_path TEXT NOT NULL DEFAULT ''
        );
        CREATE INDEX IF NOT EXISTS idx_events_ts ON events(ts);
        CREATE INDEX IF NOT EXISTS idx_events_farm ON events(farm);
        CREATE INDEX IF NOT EXISTS idx_events_kind ON events(kind);

        CREATE TABLE IF NOT EXISTS battles (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            ts REAL NOT NULL,
            farm TEXT NOT NULL DEFAULT '',
            account TEXT NOT NULL DEFAULT '',
            gold INTEGER NOT NULL DEFAULT 0,
            elixir INTEGER NOT NULL DEFAULT 0,
            dark INTEGER NOT NULL DEFAULT 0,
            stars INTEGER,
            damage REAL,
            duration_s REAL,
            strategy_arm TEXT NOT NULL DEFAULT '',
            result TEXT NOT NULL DEFAULT '',
            notes TEXT NOT NULL DEFAULT ''
        );
        CREATE INDEX IF NOT EXISTS idx_battles_ts ON battles(ts);
        CREATE INDEX IF NOT EXISTS idx_battles_farm ON battles(farm);
        """;

    private readonly Lock _lock = new();
    private readonly SqliteConnection _connection;
    private readonly SqliteCommand _insertEventCmd;
    private readonly SqliteParameter _evTs;
    private readonly SqliteParameter _evFarm;
    private readonly SqliteParameter _evAccount;
    private readonly SqliteParameter _evKind;
    private readonly SqliteParameter _evScreen;
    private readonly SqliteParameter _evMessage;
    private readonly SqliteParameter _evMeta;
    private readonly SqliteParameter _evFramePath;
    private bool _disposed;

    public string DbPath { get; }
    public RollingContext Rolling { get; }

    public HistoryStore(string dbPath, int rollingLen = CoreConstants.DefaultRollingLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        if (dbPath.Contains('\0'))
        {
            throw new ArgumentException("Database path contains null character.", nameof(dbPath));
        }

        string dataSource;
        if (string.Equals(dbPath, ":memory:", StringComparison.Ordinal))
        {
            dataSource = ":memory:";
            DbPath = ":memory:";
        }
        else
        {
            var fullPath = Path.GetFullPath(dbPath);
            var parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            dataSource = fullPath;
            DbPath = fullPath;
        }

        Rolling = new RollingContext(rollingLen);

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dataSource,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();

        _connection = new SqliteConnection(connStr);
        try
        {
            _connection.Open();
            lock (_lock)
            {
                ExecuteNonQuery("PRAGMA journal_mode=WAL;");
                ExecuteNonQuery("PRAGMA synchronous=NORMAL;");
                ExecuteNonQuery($"PRAGMA busy_timeout={BusyTimeoutMs};");
                ExecuteNonQuery(SchemaSql);
                _insertEventCmd = _connection.CreateCommand();
                _insertEventCmd.CommandText = """
                    INSERT INTO events (ts, farm, account, kind, screen, message, meta, frame_path)
                    VALUES ($ts, $farm, $account, $kind, $screen, $message, $meta, $frame_path);
                    SELECT last_insert_rowid();
                    """;
                _evTs = _insertEventCmd.Parameters.Add("$ts", SqliteType.Real);
                _evFarm = _insertEventCmd.Parameters.Add("$farm", SqliteType.Text);
                _evAccount = _insertEventCmd.Parameters.Add("$account", SqliteType.Text);
                _evKind = _insertEventCmd.Parameters.Add("$kind", SqliteType.Text);
                _evScreen = _insertEventCmd.Parameters.Add("$screen", SqliteType.Text);
                _evMessage = _insertEventCmd.Parameters.Add("$message", SqliteType.Text);
                _evMeta = _insertEventCmd.Parameters.Add("$meta", SqliteType.Text);
                _evFramePath = _insertEventCmd.Parameters.Add("$frame_path", SqliteType.Text);
                _insertEventCmd.Prepare();
            }
        }
        catch
        {
            _insertEventCmd?.Dispose();
            _connection.Dispose();
            throw;
        }
    }

    public long RecordEvent(
        string kind = "event",
        string message = "",
        string farm = "",
        string account = "",
        string screen = "",
        IDictionary<string, object?>? meta = null,
        string framePath = "",
        double? ts = null)
    {
        var eventTs = ts ?? UnixNow();
        var farmS = farm ?? "";
        var accountS = account ?? "";
        var kindS = string.IsNullOrEmpty(kind) ? "event" : kind;
        var screenS = screen ?? "";
        var messageS = message ?? "";
        var frameS = framePath ?? "";
        var metaJson = (meta is null || meta.Count == 0) ? "{}" : SerializeMeta(meta);
        var metaClean = metaJson == "{}" ? new Dictionary<string, object?>(StringComparer.Ordinal) : DeserializeMeta(metaJson);

        lock (_lock)
        {
            EnsureOpen();
            _evTs.Value = eventTs;
            _evFarm.Value = farmS;
            _evAccount.Value = accountS;
            _evKind.Value = kindS;
            _evScreen.Value = screenS;
            _evMessage.Value = messageS;
            _evMeta.Value = metaJson;
            _evFramePath.Value = frameS;

            var rawId = _insertEventCmd.ExecuteScalar();
            var eventId = rawId is null or DBNull ? 0L : Convert.ToInt64(rawId, CultureInfo.InvariantCulture);

            // Lock order is always HistoryStore._lock -> RollingContext._lock.
            Rolling.Push(new HistoryEvent(
                Id: eventId,
                Ts: eventTs,
                Farm: farmS,
                Account: accountS,
                Kind: kindS,
                Screen: screenS,
                Message: messageS,
                Meta: metaClean,
                FramePath: frameS));

            return eventId;
        }
    }

    public long RecordBattle(
        string farm = "",
        string account = "",
        long gold = 0,
        long elixir = 0,
        long dark = 0,
        int? stars = null,
        double? damage = null,
        double? durationS = null,
        string strategyArm = "",
        string result = "",
        string notes = "",
        double? ts = null)
    {
        var battleTs = ts ?? UnixNow();

        lock (_lock)
        {
            EnsureOpen();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO battles (
                    ts, farm, account, gold, elixir, dark,
                    stars, damage, duration_s, strategy_arm, result, notes
                )
                VALUES (
                    $ts, $farm, $account, $gold, $elixir, $dark,
                    $stars, $damage, $duration_s, $strategy_arm, $result, $notes
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$ts", battleTs);
            cmd.Parameters.AddWithValue("$farm", farm ?? "");
            cmd.Parameters.AddWithValue("$account", account ?? "");
            cmd.Parameters.AddWithValue("$gold", gold);
            cmd.Parameters.AddWithValue("$elixir", elixir);
            cmd.Parameters.AddWithValue("$dark", dark);
            cmd.Parameters.AddWithValue("$stars", stars.HasValue ? stars.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$damage", damage.HasValue ? damage.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$duration_s", durationS.HasValue ? durationS.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$strategy_arm", strategyArm ?? "");
            cmd.Parameters.AddWithValue("$result", result ?? "");
            cmd.Parameters.AddWithValue("$notes", notes ?? "");

            var rawId = cmd.ExecuteScalar();
            return rawId is null or DBNull ? 0L : Convert.ToInt64(rawId, CultureInfo.InvariantCulture);
        }
    }

    public IReadOnlyList<HistoryEvent> RecallHistory(
        string? query = null,
        string? farm = null,
        string? kind = null,
        double? since = null,
        double? until = null,
        int limit = DefaultLimit)
    {
        var maxRows = ClampLimit(limit);
        if (maxRows == 0)
        {
            return [];
        }

        var clauses = new List<string>();
        var parameters = new List<(string Name, object Value)>();

        if (!string.IsNullOrEmpty(query))
        {
            var pattern = $"%{EscapeLike(query)}%";
            clauses.Add(
                "(message LIKE $q ESCAPE '\\' OR screen LIKE $q ESCAPE '\\' " +
                "OR kind LIKE $q ESCAPE '\\' OR account LIKE $q ESCAPE '\\' " +
                "OR meta LIKE $q ESCAPE '\\')");
            parameters.Add(("$q", pattern));
        }
        if (!string.IsNullOrEmpty(farm))
        {
            clauses.Add("farm = $farm");
            parameters.Add(("$farm", farm));
        }
        if (!string.IsNullOrEmpty(kind))
        {
            clauses.Add("kind = $kind");
            parameters.Add(("$kind", kind));
        }
        if (since.HasValue)
        {
            clauses.Add("ts >= $since");
            parameters.Add(("$since", since.Value));
        }
        if (until.HasValue)
        {
            clauses.Add("ts <= $until");
            parameters.Add(("$until", until.Value));
        }

        var where = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : "";
        var sql =
            "SELECT id, ts, farm, account, kind, screen, message, meta, frame_path " +
            $"FROM events {where} ORDER BY ts DESC, id DESC LIMIT $limit;";

        lock (_lock)
        {
            EnsureOpen();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value);
            }
            cmd.Parameters.AddWithValue("$limit", maxRows);

            var results = new List<HistoryEvent>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(new HistoryEvent(
                    Id: reader.IsDBNull(0) ? null : reader.GetInt64(0),
                    Ts: reader.GetDouble(1),
                    Farm: reader.GetString(2),
                    Account: reader.GetString(3),
                    Kind: reader.GetString(4),
                    Screen: reader.GetString(5),
                    Message: reader.GetString(6),
                    Meta: DeserializeMeta(reader.IsDBNull(7) ? null : reader.GetString(7)),
                    FramePath: reader.GetString(8)));
            }
            return results;
        }
    }

    public IReadOnlyList<BattleRecord> RecallBattles(
        string? farm = null,
        double? since = null,
        int limit = DefaultLimit)
    {
        var maxRows = ClampLimit(limit);
        if (maxRows == 0)
        {
            return [];
        }

        var clauses = new List<string>();
        var parameters = new List<(string Name, object Value)>();

        if (!string.IsNullOrEmpty(farm))
        {
            clauses.Add("farm = $farm");
            parameters.Add(("$farm", farm));
        }
        if (since.HasValue)
        {
            clauses.Add("ts >= $since");
            parameters.Add(("$since", since.Value));
        }

        var where = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : "";
        var sql =
            "SELECT id, ts, farm, account, gold, elixir, dark, " +
            "stars, damage, duration_s, strategy_arm, result, notes " +
            $"FROM battles {where} ORDER BY ts DESC, id DESC LIMIT $limit;";

        lock (_lock)
        {
            EnsureOpen();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value);
            }
            cmd.Parameters.AddWithValue("$limit", maxRows);

            var results = new List<BattleRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(new BattleRecord(
                    Id: reader.IsDBNull(0) ? null : reader.GetInt64(0),
                    Ts: reader.GetDouble(1),
                    Farm: reader.GetString(2),
                    Account: reader.GetString(3),
                    Gold: reader.GetInt64(4),
                    Elixir: reader.GetInt64(5),
                    Dark: reader.GetInt64(6),
                    Stars: reader.IsDBNull(7) ? null : reader.GetInt32(7),
                    Damage: reader.IsDBNull(8) ? null : reader.GetDouble(8),
                    DurationS: reader.IsDBNull(9) ? null : reader.GetDouble(9),
                    StrategyArm: reader.GetString(10),
                    Result: reader.GetString(11),
                    Notes: reader.GetString(12)));
            }
            return results;
        }
    }

    public HistorySummary Summary(string? farm = null, double? since = null)
    {
        var clauses = new List<string>();
        var parameters = new List<(string Name, object Value)>();

        if (!string.IsNullOrEmpty(farm))
        {
            clauses.Add("farm = $farm");
            parameters.Add(("$farm", farm));
        }
        if (since.HasValue)
        {
            clauses.Add("ts >= $since");
            parameters.Add(("$since", since.Value));
        }

        var where = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : "";

        lock (_lock)
        {
            EnsureOpen();

            var eventsByKind = new Dictionary<string, int>(StringComparer.Ordinal);
            var eventTotal = 0;
            using (var kindCmd = _connection.CreateCommand())
            {
                kindCmd.CommandText = $"SELECT kind, COUNT(*) AS n FROM events {where} GROUP BY kind;";
                foreach (var (name, value) in parameters)
                {
                    kindCmd.Parameters.AddWithValue(name, value);
                }
                using var reader = kindCmd.ExecuteReader();
                while (reader.Read())
                {
                    var count = reader.GetInt32(1);
                    eventsByKind[reader.GetString(0)] = count;
                    eventTotal += count;
                }
            }

            using var battleCmd = _connection.CreateCommand();
            battleCmd.CommandText = $"""
                SELECT
                    COUNT(*) AS battles,
                    COALESCE(SUM(gold), 0) AS gold,
                    COALESCE(SUM(elixir), 0) AS elixir,
                    COALESCE(SUM(dark), 0) AS dark,
                    COALESCE(SUM(CASE
                        WHEN stars >= 1 OR (stars IS NULL AND LOWER(result) = 'win') THEN 1
                        ELSE 0
                    END), 0) AS wins,
                    COALESCE(SUM(CASE
                        WHEN stars = 0 OR (stars IS NULL AND LOWER(result) = 'loss') THEN 1
                        ELSE 0
                    END), 0) AS losses,
                    AVG(stars) AS avg_stars,
                    AVG(damage) AS avg_damage,
                    AVG(duration_s) AS avg_duration_s,
                    AVG(gold) AS avg_gold,
                    AVG(elixir) AS avg_elixir,
                    AVG(dark) AS avg_dark
                FROM battles {where};
                """;
            foreach (var (name, value) in parameters)
            {
                battleCmd.Parameters.AddWithValue(name, value);
            }

            using var bReader = battleCmd.ExecuteReader();
            bReader.Read();
            var battles = bReader.GetInt32(0);
            return new HistorySummary(
                Farm: farm,
                Since: since,
                Events: eventTotal,
                EventsByKind: eventsByKind,
                Battles: battles,
                Wins: bReader.GetInt32(4),
                Losses: bReader.GetInt32(5),
                Gold: bReader.GetInt64(1),
                Elixir: bReader.GetInt64(2),
                Dark: bReader.GetInt64(3),
                AvgStars: OptionalRound(bReader, 6),
                AvgDamage: OptionalRound(bReader, 7),
                AvgDurationS: OptionalRound(bReader, 8),
                AvgGold: battles > 0 && !bReader.IsDBNull(9) ? Math.Round(bReader.GetDouble(9), 2) : 0.0,
                AvgElixir: battles > 0 && !bReader.IsDBNull(10) ? Math.Round(bReader.GetDouble(10), 2) : 0.0,
                AvgDark: battles > 0 && !bReader.IsDBNull(11) ? Math.Round(bReader.GetDouble(11), 2) : 0.0);
        }
    }

    public int Prune(double keepDays = 30.0)
    {
        if (!double.IsFinite(keepDays) || keepDays < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(keepDays), "keepDays must be finite and non-negative.");
        }

        var cutoff = UnixNow() - (keepDays * SecondsPerDay);
        lock (_lock)
        {
            EnsureOpen();
            using var tx = _connection.BeginTransaction();
            int deleted;
            using (var cmdEvents = _connection.CreateCommand())
            {
                cmdEvents.Transaction = tx;
                cmdEvents.CommandText = "DELETE FROM events WHERE ts < $cutoff;";
                cmdEvents.Parameters.AddWithValue("$cutoff", cutoff);
                deleted = Math.Max(0, cmdEvents.ExecuteNonQuery());
            }
            using (var cmdBattles = _connection.CreateCommand())
            {
                cmdBattles.Transaction = tx;
                cmdBattles.CommandText = "DELETE FROM battles WHERE ts < $cutoff;";
                cmdBattles.Parameters.AddWithValue("$cutoff", cutoff);
                deleted += Math.Max(0, cmdBattles.ExecuteNonQuery());
            }
            tx.Commit();
            return deleted;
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
            _insertEventCmd.Dispose();
            _connection.Close();
            _connection.Dispose();
        }
    }

    private void ExecuteNonQuery(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static int ClampLimit(int limit) => Math.Clamp(limit, 0, MaxLimit);

    internal static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    internal static double UnixNow() =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static double? OptionalRound(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Math.Round(reader.GetDouble(ordinal), 2);

    private static string SerializeMeta(IDictionary<string, object?>? meta)
    {
        if (meta is null)
        {
            return "{}";
        }
        try
        {
            return JsonSerializer.Serialize(meta);
        }
        catch (Exception ex)
        {
            var fallback = new Dictionary<string, string>
            {
                ["_unserializable"] = ex.GetType().Name
            };
            return JsonSerializer.Serialize(fallback);
        }
    }

    private static Dictionary<string, object?> DeserializeMeta(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return new Dictionary<string, object?>();
        }
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new Dictionary<string, object?> { ["_value"] = ConvertJsonElement(doc.RootElement) };
            }
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                dict[prop.Name] = ConvertJsonElement(prop.Value);
            }
            return dict;
        }
        catch (JsonException)
        {
            return new Dictionary<string, object?> { ["_raw"] = raw };
        }
    }

    private static object? ConvertJsonElement(JsonElement elem) => elem.ValueKind switch
    {
        JsonValueKind.String => elem.GetString(),
        JsonValueKind.Number when elem.TryGetInt64(out var l) => l,
        JsonValueKind.Number => elem.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => elem.GetRawText()
    };
}
