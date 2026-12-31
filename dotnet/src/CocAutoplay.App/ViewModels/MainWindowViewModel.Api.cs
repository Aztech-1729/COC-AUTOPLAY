using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Threading;
using CocAutoplay.App.Services;
using CocAutoplay.Core;

namespace CocAutoplay.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _cocApiPollCts;
    private Task? _cocApiPollTask;
    private DispatcherTimer? _cocApiCountdownTimer;
    private int _cocApiSyncInProgress;
    private int _cocApiConsecutiveFailures;
    private DateTimeOffset? _nextCocApiSyncUtc;
    private string _cocApiLastSyncClock = string.Empty;
    private string _cocApiLastErrorShort = string.Empty;

    private bool _cocApiEnabled;
    private bool _cocApiClashKingEnabled;
    private string _cocApiTokenInput = string.Empty;
    private string _cocApiBaseUrlInput = CocApiClient.DefaultBaseUrl;
    private int _cocApiPollMinutes = CocApiClient.DefaultPollMinutes;
    private bool _cocApiTokenFromEnv;
    private bool _isSyncingCocApi;
    private bool _suppressCocApiSave;
    private string _cocApiStatusBadgeText = "OFF";
    private string _cocApiStatusState = "off";
    private string _cocApiStatusMessage = "Create a free IP-bound key at developer.clashofclans.com · 0 MB VM RAM (preserves village.json timers).";
    private string _cocApiLastSyncLine = "coc_api.toml · 5m poll";

    public ObservableCollection<int> CocApiPollMinuteOptions { get; } = [1, 2, 5, 10, 15, 30, 60];

    public RelayCommand SyncCocApiCommand { get; private set; } = null!;

    public bool CocApiEnabled
    {
        get => _cocApiEnabled;
        set
        {
            if (!SetProperty(ref _cocApiEnabled, value))
                return;

            if (!_suppressCocApiSave)
            {
                SaveCurrentCocApiConfig(out var msg);
                if (!value)
                {
                    _cocApiConsecutiveFailures = 0;
                    _cocApiLastErrorShort = string.Empty;
                    SetCocApiStatus("OFF", "off", $"Official API polling disabled. {msg}");
                }
                else
                {
                    SetCocApiStatus(
                        HasAnyCocApiToken ? "READY" : "NO TOKEN",
                        HasAnyCocApiToken ? "ready" : "warn",
                        HasAnyCocApiToken
                            ? "Enabled — auto-polling active; click Test & Sync All to fetch live levels, war & raids (0 MB VM RAM)."
                            : "Enabled — paste a Bearer JWT from developer.clashofclans.com or set COC_API_TOKEN.");
                }
                ConfigureCocApiPollLoop(LivePollingEnabled);
            }
        }
    }

    public bool CocApiClashKingEnabled
    {
        get => _cocApiClashKingEnabled;
        set
        {
            if (!SetProperty(ref _cocApiClashKingEnabled, value))
                return;

            if (!_suppressCocApiSave)
            {
                SaveCurrentCocApiConfig(out var msg);
                SetCocApiStatus(
                    _cocApiStatusBadgeText,
                    _cocApiStatusState,
                    value
                        ? $"ClashKing read-only war history enabled (api.clashk.ing, no auth sent). {msg}"
                        : $"ClashKing war history disabled. {msg}");
            }
        }
    }

    public int CocApiPollMinutes
    {
        get => _cocApiPollMinutes;
        set
        {
            var clamped = Math.Clamp(value, 1, 60);
            if (!SetProperty(ref _cocApiPollMinutes, clamped))
                return;

            if (!_suppressCocApiSave)
            {
                SaveCurrentCocApiConfig(out _);
                ConfigureCocApiPollLoop(LivePollingEnabled);
                UpdateCocApiConfigMetaLine();
            }
        }
    }

    public string CocApiTokenInput
    {
        get => _cocApiTokenInput;
        set
        {
            if (SetProperty(ref _cocApiTokenInput, value))
                OnPropertyChanged(nameof(HasAnyCocApiToken));
        }
    }

    public string CocApiBaseUrlInput
    {
        get => _cocApiBaseUrlInput;
        set => SetProperty(ref _cocApiBaseUrlInput, value);
    }

    public bool HasAnyCocApiToken =>
        _cocApiTokenFromEnv || !string.IsNullOrWhiteSpace(_cocApiTokenInput);

    public bool IsSyncingCocApi
    {
        get => _isSyncingCocApi;
        private set
        {
            if (!SetProperty(ref _isSyncingCocApi, value))
                return;
            OnPropertyChanged(nameof(CanSyncCocApi));
            OnPropertyChanged(nameof(CocApiSyncButtonText));
            SyncCocApiCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanSyncCocApi => !_isSyncingCocApi;
    public string CocApiSyncButtonText => _isSyncingCocApi ? "Syncing..." : "Test & Sync All";

    public string CocApiStatusBadgeText
    {
        get => _cocApiStatusBadgeText;
        private set => SetProperty(ref _cocApiStatusBadgeText, value);
    }

    public IBrush CocApiBadgeBg => _cocApiStatusState switch
    {
        "live" => EmeraldSoft,
        "syncing" => CyanSoft,
        "ready" => CyanSoft,
        "warn" => GoldSoft,
        "error" => RoseSoft,
        _ => SlateSoft
    };

    public IBrush CocApiBadgeBorder => _cocApiStatusState switch
    {
        "live" => EmeraldBorder,
        "syncing" => CyanBorder,
        "ready" => CyanBorder,
        "warn" => GoldBorder,
        "error" => RoseBorder,
        _ => SlateBorder
    };

    public IBrush CocApiBadgeFg => _cocApiStatusState switch
    {
        "live" => EmeraldFg,
        "syncing" => CyanFg,
        "ready" => CyanFg,
        "warn" => GoldFg,
        "error" => RoseFg,
        _ => SlateFg
    };

    public string CocApiStatusMessage
    {
        get => _cocApiStatusMessage;
        private set => SetProperty(ref _cocApiStatusMessage, value);
    }

    public string CocApiLastSyncLine
    {
        get => _cocApiLastSyncLine;
        private set => SetProperty(ref _cocApiLastSyncLine, value);
    }

    private void InitializeCocApi(bool enableLivePolling)
    {
        SyncCocApiCommand = new RelayCommand(() => _ = SyncAllCocApiAsync(saveConfigFirst: true), () => CanSyncCocApi);

        var cfg = CocApiClient.LoadConfig(_dataService.WorkspaceRoot);
        _cocApiTokenFromEnv = cfg.IsTokenFromEnvironment();
        _cocApiPollMinutes = cfg.EffectivePollMinutes;
        EnsureCocApiPollOption(_cocApiPollMinutes);

        _suppressCocApiSave = true;
        try
        {
            _cocApiEnabled = cfg.Enabled;
            _cocApiClashKingEnabled = cfg.ClashKingEnabled;
            _cocApiTokenInput = cfg.Token;
            _cocApiBaseUrlInput = cfg.EffectiveBaseUrl;
            OnPropertyChanged(nameof(CocApiEnabled));
            OnPropertyChanged(nameof(CocApiClashKingEnabled));
            OnPropertyChanged(nameof(CocApiPollMinutes));
            OnPropertyChanged(nameof(CocApiTokenInput));
            OnPropertyChanged(nameof(CocApiBaseUrlInput));
            OnPropertyChanged(nameof(HasAnyCocApiToken));
        }
        finally
        {
            _suppressCocApiSave = false;
        }

        PropertyChanged += OnCocApiHostPropertyChanged;
        LiveAccounts.CollectionChanged += OnCocApiAccountsChanged;
        RefreshCocApiWarCachesOnTiles();

        if (cfg.Enabled && !string.IsNullOrWhiteSpace(cfg.ResolveEffectiveToken()))
        {
            SetCocApiStatus("READY", "ready", "Official CoC API ready — live levels, war & raids (0 MB VM RAM).");
        }
        else if (cfg.Enabled)
        {
            SetCocApiStatus("NO TOKEN", "warn", "Set COC_API_TOKEN or paste a key from developer.clashofclans.com.");
        }
        else
        {
            SetCocApiStatus("OFF", "off", "Create a free IP-bound key at developer.clashofclans.com · Optional proxy: cocproxy.royaleapi.dev/v1");
        }

        ConfigureCocApiPollLoop(enableLivePolling);
        UpdateCocApiConfigMetaLine();
    }

    private void OnCocApiHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectedAccountTile) && SelectedAccountTile is { } tile)
            LoadWarCacheForTile(tile);
    }

    private void OnCocApiAccountsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshCocApiWarCachesOnTiles();
    }

    private void ConfigureCocApiPollLoop(bool allowLoop)
    {
        StopCocApiPollLoop();

        if (!allowLoop || _disposed || !_cocApiEnabled || !HasAnyCocApiToken)
        {
            _nextCocApiSyncUtc = null;
            UpdateCocApiConfigMetaLine();
            return;
        }

        var cts = new CancellationTokenSource();
        _cocApiPollCts = cts;
        var initialDelay = CocApiClient.ComputeNextPollDelay(_cocApiPollMinutes, _cocApiConsecutiveFailures);
        _nextCocApiSyncUtc = DateTimeOffset.UtcNow + initialDelay;
        UpdateCocApiConfigMetaLine();

        _cocApiPollTask = Task.Run(() => RunCocApiPollLoopAsync(cts.Token));

        _cocApiCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _cocApiCountdownTimer.Tick += (_, _) =>
        {
            if (_disposed)
                return;
            UpdateCocApiConfigMetaLine();
            for (var i = 0; i < LiveAccounts.Count; i++)
                LiveAccounts[i].TickWarRaidCountdown();
        };
        _cocApiCountdownTimer.Start();
    }

    private void EnsureCocApiPollOption(int minutes)
    {
        if (CocApiPollMinuteOptions.Contains(minutes))
            return;
        var idx = 0;
        while (idx < CocApiPollMinuteOptions.Count && CocApiPollMinuteOptions[idx] < minutes)
            idx++;
        CocApiPollMinuteOptions.Insert(idx, minutes);
    }

    private void StopCocApiPollLoop()
    {
        _cocApiCountdownTimer?.Stop();
        _cocApiCountdownTimer = null;

        var oldCts = _cocApiPollCts;
        var oldTask = _cocApiPollTask;
        _cocApiPollCts = null;
        _cocApiPollTask = null;
        if (oldCts is not null)
        {
            try
            {
                oldCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            if (oldTask is null || oldTask.IsCompleted)
                oldCts.Dispose();
            else
                _ = oldTask.ContinueWith(_ => oldCts.Dispose(), TaskScheduler.Default);
        }
    }

    private async Task RunCocApiPollLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && !_disposed)
        {
            var delay = CocApiClient.ComputeNextPollDelay(_cocApiPollMinutes, _cocApiConsecutiveFailures);
            var targetUtc = DateTimeOffset.UtcNow + delay;
            _nextCocApiSyncUtc = targetUtc;
            PostToUi(UpdateCocApiConfigMetaLine);

            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (cancellationToken.IsCancellationRequested || _disposed || !_cocApiEnabled || !HasAnyCocApiToken)
                break;

            await SyncAllCocApiAsync(saveConfigFirst: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private CocApiConfig BuildCurrentCocApiConfig() => new(
        Enabled: _cocApiEnabled,
        Token: (_cocApiTokenInput ?? string.Empty).Trim(),
        PollMinutes: Math.Clamp(_cocApiPollMinutes, 1, 60),
        BaseUrl: CocApiClient.NormalizeBaseUrl(_cocApiBaseUrlInput),
        ClashKingEnabled: _cocApiClashKingEnabled);

    private bool SaveCurrentCocApiConfig(out string message)
    {
        var cfg = BuildCurrentCocApiConfig();
        _cocApiTokenFromEnv = cfg.IsTokenFromEnvironment();
        _cocApiBaseUrlInput = cfg.EffectiveBaseUrl;
        _cocApiPollMinutes = cfg.EffectivePollMinutes;
        OnPropertyChanged(nameof(CocApiBaseUrlInput));
        OnPropertyChanged(nameof(CocApiPollMinutes));
        OnPropertyChanged(nameof(HasAnyCocApiToken));
        UpdateCocApiConfigMetaLine();
        return CocApiClient.SaveConfig(_dataService.WorkspaceRoot, cfg, out message);
    }

    private void UpdateCocApiConfigMetaLine()
    {
        var src = _cocApiTokenFromEnv ? $"ENV: {CocApiClient.TokenEnvVar}" : CocApiClient.ConfigFileName;
        var parts = new List<string>(4)
        {
            src,
            string.Create(CultureInfo.InvariantCulture, $"{_cocApiPollMinutes}m")
        };

        if (_isSyncingCocApi)
        {
            parts.Add("syncing...");
        }
        else if (_cocApiEnabled && HasAnyCocApiToken && _nextCocApiSyncUtc is { } nextUtc)
        {
            var remaining = nextUtc - DateTimeOffset.UtcNow;
            var label = $"Next sync in {CocApiClient.FormatCountdownShort(remaining)}";
            if (_cocApiConsecutiveFailures > 0)
                label += " (backoff)";
            parts.Add(label);
        }
        else if (!string.IsNullOrWhiteSpace(_cocApiLastSyncClock))
        {
            parts.Add(_cocApiLastSyncClock);
        }

        if (!string.IsNullOrWhiteSpace(_cocApiLastErrorShort))
            parts.Add(_cocApiLastErrorShort);

        CocApiLastSyncLine = string.Join(" · ", parts);
    }

    private void SetCocApiStatus(string badge, string state, string message)
    {
        _cocApiStatusState = state;
        CocApiStatusBadgeText = badge;
        CocApiStatusMessage = message;
        OnPropertyChanged(nameof(CocApiBadgeBg));
        OnPropertyChanged(nameof(CocApiBadgeBorder));
        OnPropertyChanged(nameof(CocApiBadgeFg));
    }

    public Task SyncAllCocApiAsync(bool saveConfigFirst = true) =>
        SyncAllCocApiAsync(saveConfigFirst, cancellationToken: _cocApiPollCts?.Token ?? CancellationToken.None);

    public async Task SyncAllCocApiAsync(bool saveConfigFirst, CancellationToken cancellationToken)
    {
        if (_disposed || cancellationToken.IsCancellationRequested)
            return;

        if (Interlocked.CompareExchange(ref _cocApiSyncInProgress, 1, 0) != 0)
            return;

        try
        {
            if (saveConfigFirst)
            {
                if (!_cocApiEnabled && HasAnyCocApiToken)
                {
                    _suppressCocApiSave = true;
                    _cocApiEnabled = true;
                    OnPropertyChanged(nameof(CocApiEnabled));
                    _suppressCocApiSave = false;
                }

                if (!SaveCurrentCocApiConfig(out var saveMsg))
                {
                    SetCocApiStatus("SAVE ERR", "error", saveMsg);
                    return;
                }
            }

            var cfg = BuildCurrentCocApiConfig();
            var effectiveToken = cfg.ResolveEffectiveToken();
            if (string.IsNullOrWhiteSpace(effectiveToken))
            {
                SetCocApiStatus("NO TOKEN", "warn", "API token not set. Create a free IP-bound key at developer.clashofclans.com or set COC_API_TOKEN.");
                return;
            }

            var targets = CollectCocApiTargets();
            if (targets.Count == 0)
            {
                SetCocApiStatus("NO TAGS", "warn", "No player tags found in instances/*/extras.json or village.json yet.");
                return;
            }

            PostToUi(() =>
            {
                IsSyncingCocApi = true;
                SetCocApiStatus(
                    "SYNCING",
                    "syncing",
                    string.Create(CultureInfo.InvariantCulture, $"Syncing {targets.Count} account(s) + war/raids over HTTPS (0 MB VM RAM)..."));
                UpdateCocApiConfigMetaLine();
            });

            var synced = 0;
            var failed = 0;
            var warUpdated = 0;
            var retryableFailureSeen = false;
            CocApiResult? firstFailure = null;

            using var client = new CocApiClient(cfg);
            using var ckClient = cfg.ClashKingEnabled ? new ClashKingClient() : null;
            var clanWarCache = new Dictionary<string, CocApiCurrentWarResult>(StringComparer.OrdinalIgnoreCase);

            foreach (var (_, instanceDir, tag) in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed)
                    return;

                var result = await client.GetPlayerAsync(tag, cancellationToken).ConfigureAwait(false);
                if (result.Success && result.Player is not null)
                {
                    CocApiClient.SaveCache(instanceDir, result.Player);
                    synced++;

                    if (await SyncClanWarAndRaidsAsync(
                            client,
                            ckClient,
                            clanWarCache,
                            instanceDir,
                            result.Player,
                            cancellationToken).ConfigureAwait(false))
                    {
                        warUpdated++;
                    }
                    continue;
                }

                failed++;
                firstFailure ??= result;
                if (CocApiClient.IsRetryableError(result.ErrorKind))
                    retryableFailureSeen = true;

                // Stop immediately on auth / IP / throttling / maintenance errors instead of hammering remaining tags.
                if (result.ErrorKind is CocApiErrorKind.MissingToken
                    or CocApiErrorKind.InvalidIp
                    or CocApiErrorKind.Unauthorized
                    or CocApiErrorKind.RateLimited
                    or CocApiErrorKind.Maintenance)
                {
                    break;
                }
            }

            if (_disposed || cancellationToken.IsCancellationRequested)
                return;

            await RefreshLiveTelemetryAsync(queryLdPlayer: false).ConfigureAwait(false);

            PostToUi(() =>
            {
                if (_disposed)
                    return;

                RefreshCocApiWarCachesOnTiles();
                var nowLocal = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

                if (synced > 0 && failed == 0)
                {
                    _cocApiConsecutiveFailures = 0;
                    _cocApiLastErrorShort = string.Empty;
                    _cocApiLastSyncClock = $"last {nowLocal}";
                    var warNote = warUpdated > 0
                        ? string.Create(CultureInfo.InvariantCulture, $" · {warUpdated} war/raid")
                        : string.Empty;
                    SetCocApiStatus(
                        "API LIVE",
                        "live",
                        string.Create(CultureInfo.InvariantCulture, $"Synced {synced}/{targets.Count} accounts{warNote} (0 MB VM RAM · timers kept)."));
                    RecordEvent("ok", "coc-api", string.Create(CultureInfo.InvariantCulture, $"Synced {synced}/{targets.Count} account(s){warNote} via official CoC API (0 MB VM RAM)."));
                }
                else if (synced > 0 && firstFailure is not null)
                {
                    if (retryableFailureSeen)
                        _cocApiConsecutiveFailures++;
                    _cocApiLastSyncClock = $"partial {nowLocal}";
                    _cocApiLastErrorShort = $"err: {firstFailure.ErrorKind}";
                    SetCocApiStatus(
                        "PARTIAL",
                        "warn",
                        string.Create(CultureInfo.InvariantCulture, $"Synced {synced}/{targets.Count}; error: {firstFailure.Message}"));
                    RecordEvent("warn", "coc-api", firstFailure.Message);
                }
                else if (firstFailure is not null)
                {
                    _cocApiConsecutiveFailures++;
                    var (badge, state) = firstFailure.ErrorKind switch
                    {
                        CocApiErrorKind.InvalidIp => ("IP MISMATCH", "error"),
                        CocApiErrorKind.Unauthorized => ("AUTH ERROR", "error"),
                        CocApiErrorKind.RateLimited => ("RATE LIMIT", "warn"),
                        CocApiErrorKind.Maintenance => ("MAINTENANCE", "warn"),
                        CocApiErrorKind.Timeout or CocApiErrorKind.NetworkError => ("OFFLINE", "warn"),
                        CocApiErrorKind.NotFound => ("NOT FOUND", "warn"),
                        _ => ("ERROR", "error")
                    };
                    _cocApiLastSyncClock = $"fail {nowLocal}";
                    _cocApiLastErrorShort = $"err: {badge}";
                    SetCocApiStatus(badge, state, firstFailure.Message);
                    RecordEvent(state == "error" ? "error" : "warn", "coc-api", firstFailure.Message);
                }

                if (saveConfigFirst)
                    ConfigureCocApiPollLoop(LivePollingEnabled);
                else
                    UpdateCocApiConfigMetaLine();
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Clean shutdown / reconfiguration cancellation.
        }
        finally
        {
            Interlocked.Exchange(ref _cocApiSyncInProgress, 0);
            if (!_disposed)
                PostToUi(() =>
                {
                    IsSyncingCocApi = false;
                    UpdateCocApiConfigMetaLine();
                });
        }
    }

    private static async Task<bool> SyncClanWarAndRaidsAsync(
        CocApiClient client,
        ClashKingClient? ckClient,
        Dictionary<string, CocApiCurrentWarResult> clanWarCache,
        string instanceDir,
        CocApiPlayerSnapshot player,
        CancellationToken cancellationToken)
    {
        var previous = CocApiClient.LoadWarCache(instanceDir);
        var ckStats = previous?.ClashKingWarStats;

        if (ckClient is not null && !string.IsNullOrWhiteSpace(player.Tag))
        {
            var ckResult = await ckClient.GetPlayerWarStatsAsync(player.Tag, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (ckResult.Success && ckResult.Stats is not null)
                ckStats = ckResult.Stats;
        }

        var clanTag = CocApiClient.NormalizePlayerTag(player.Clan?.Tag);
        if (string.IsNullOrEmpty(clanTag))
        {
            var emptyCache = new CocApiWarCache(
                ClanTag: string.Empty,
                ClanName: string.Empty,
                PlayerTag: player.Tag,
                CurrentWar: null,
                CapitalRaid: null,
                ClashKingWarStats: ckStats,
                FetchedAtUtc: DateTimeOffset.UtcNow,
                Source: CocApiClient.OfficialSource);
            return CocApiClient.SaveWarCache(instanceDir, emptyCache);
        }

        if (!clanWarCache.TryGetValue(clanTag, out var warResult))
        {
            warResult = await client.GetCurrentWarAsync(clanTag, cancellationToken).ConfigureAwait(false);
            clanWarCache[clanTag] = warResult;
        }

        var raidResult = await client.GetCapitalRaidSeasonsAsync(
            clanTag,
            player.Tag,
            limit: 1,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var sameClanPrev = previous is not null &&
                           string.Equals(previous.ClanTag, clanTag, StringComparison.OrdinalIgnoreCase)
            ? previous
            : null;

        var mergedWar = (warResult.Success || warResult.IsPrivateWarLog) && warResult.War is not null
            ? warResult.War
            : sameClanPrev?.CurrentWar;

        var mergedRaid = raidResult.Success && raidResult.RaidSeason is not null
            ? raidResult.RaidSeason
            : sameClanPrev?.CapitalRaid;

        var updated = new CocApiWarCache(
            ClanTag: clanTag,
            ClanName: player.Clan?.Name ?? string.Empty,
            PlayerTag: player.Tag,
            CurrentWar: mergedWar,
            CapitalRaid: mergedRaid,
            ClashKingWarStats: ckStats,
            FetchedAtUtc: DateTimeOffset.UtcNow,
            Source: CocApiClient.OfficialSource);

        return CocApiClient.SaveWarCache(instanceDir, updated);
    }

    private void RefreshCocApiWarCachesOnTiles()
    {
        for (var i = 0; i < LiveAccounts.Count; i++)
            LoadWarCacheForTile(LiveAccounts[i]);
    }

    private void LoadWarCacheForTile(LiveAccountTileViewModel tile)
    {
        var instDir = ResolveTileInstanceDir(tile);
        if (string.IsNullOrWhiteSpace(instDir))
            return;

        tile.WarCache = CocApiClient.LoadWarCache(instDir);
    }

    private string ResolveTileInstanceDir(LiveAccountTileViewModel tile)
    {
        if (!string.IsNullOrWhiteSpace(tile.InstanceDir))
            return tile.InstanceDir;
        var root = _dataService.WorkspaceRoot;
        if (string.IsNullOrWhiteSpace(root))
            return string.Empty;
        return tile.FarmNumber <= 1
            ? root
            : Path.Combine(root, "instances", tile.FarmNumber.ToString(CultureInfo.InvariantCulture));
    }

    private List<(string AccountName, string InstanceDir, string Tag)> CollectCocApiTargets()
    {
        var targets = new List<(string AccountName, string InstanceDir, string Tag)>();
        var root = _dataService.WorkspaceRoot;

        foreach (var tile in LiveAccounts)
        {
            var instDir = ResolveTileInstanceDir(tile);
            if (string.IsNullOrWhiteSpace(instDir))
                continue;

            var tag = CocApiClient.NormalizePlayerTag(tile.PlayerTag);
            if (string.IsNullOrEmpty(tag))
                tag = CocApiClient.NormalizePlayerTag(tile.Extras?.PlayerTag);
            if (string.IsNullOrEmpty(tag))
                tag = CocApiClient.NormalizePlayerTag(tile.ApiSnapshot?.Tag);
            if (string.IsNullOrEmpty(tag))
                tag = CocApiClient.NormalizePlayerTag(LiveTelemetryService.ReadExtrasJson(instDir)?.PlayerTag);
            if (string.IsNullOrEmpty(tag))
                tag = CocApiClient.NormalizePlayerTag(CharacterRosterService.LoadFromInstance(root, instDir, tile.AccountName).PlayerTag);

            if (!string.IsNullOrEmpty(tag))
                targets.Add((tile.AccountName, instDir, tag));
        }

        return targets;
    }

    private void DisposeCocApi()
    {
        PropertyChanged -= OnCocApiHostPropertyChanged;
        LiveAccounts.CollectionChanged -= OnCocApiAccountsChanged;
        StopCocApiPollLoop();
    }
}
