using System.Globalization;
using Avalonia.Media;
using Avalonia.Threading;
using CocAutoplay.App.Services;
using CocAutoplay.Core;

namespace CocAutoplay.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private DispatcherTimer? _cocApiPollTimer;
    private bool _cocApiEnabled;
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
                    SetCocApiStatus("OFF", "off", $"Official API polling disabled. {msg}");
                else
                    SetCocApiStatus(
                        HasAnyCocApiToken ? "READY" : "NO TOKEN",
                        HasAnyCocApiToken ? "ready" : "warn",
                        HasAnyCocApiToken
                            ? "Enabled — click Test & Sync All to fetch live account levels (0 MB VM RAM)."
                            : "Enabled — paste a Bearer JWT from developer.clashofclans.com or set COC_API_TOKEN.");
                ConfigureCocApiPollTimer(LivePollingEnabled);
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

        _suppressCocApiSave = true;
        try
        {
            _cocApiEnabled = cfg.Enabled;
            _cocApiTokenInput = cfg.Token;
            _cocApiBaseUrlInput = cfg.EffectiveBaseUrl;
            OnPropertyChanged(nameof(CocApiEnabled));
            OnPropertyChanged(nameof(CocApiTokenInput));
            OnPropertyChanged(nameof(CocApiBaseUrlInput));
            OnPropertyChanged(nameof(HasAnyCocApiToken));
        }
        finally
        {
            _suppressCocApiSave = false;
        }

        UpdateCocApiConfigMetaLine();
        if (cfg.Enabled && !string.IsNullOrWhiteSpace(cfg.ResolveEffectiveToken()))
        {
            SetCocApiStatus("READY", "ready", "Official CoC API ready — click Test & Sync All (0 MB VM RAM).");
        }
        else if (cfg.Enabled)
        {
            SetCocApiStatus("NO TOKEN", "warn", "Set COC_API_TOKEN or paste a key from developer.clashofclans.com.");
        }
        else
        {
            SetCocApiStatus("OFF", "off", "Create a free IP-bound key at developer.clashofclans.com · Optional proxy: cocproxy.royaleapi.dev/v1");
        }

        ConfigureCocApiPollTimer(enableLivePolling);
    }

    private void ConfigureCocApiPollTimer(bool allowTimer)
    {
        _cocApiPollTimer?.Stop();
        _cocApiPollTimer = null;

        if (!allowTimer || !_cocApiEnabled || !HasAnyCocApiToken)
            return;

        _cocApiPollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(Math.Clamp(_cocApiPollMinutes, 1, 60))
        };
        _cocApiPollTimer.Tick += (_, _) => _ = SyncAllCocApiAsync(saveConfigFirst: false);
        _cocApiPollTimer.Start();
    }

    private CocApiConfig BuildCurrentCocApiConfig() => new(
        Enabled: _cocApiEnabled,
        Token: (_cocApiTokenInput ?? string.Empty).Trim(),
        PollMinutes: Math.Clamp(_cocApiPollMinutes, 1, 60),
        BaseUrl: CocApiClient.NormalizeBaseUrl(_cocApiBaseUrlInput));

    private bool SaveCurrentCocApiConfig(out string message)
    {
        var cfg = BuildCurrentCocApiConfig();
        _cocApiTokenFromEnv = cfg.IsTokenFromEnvironment();
        _cocApiBaseUrlInput = cfg.EffectiveBaseUrl;
        OnPropertyChanged(nameof(CocApiBaseUrlInput));
        OnPropertyChanged(nameof(HasAnyCocApiToken));
        UpdateCocApiConfigMetaLine();
        return CocApiClient.SaveConfig(_dataService.WorkspaceRoot, cfg, out message);
    }

    private void UpdateCocApiConfigMetaLine(string? syncSuffix = null)
    {
        var src = _cocApiTokenFromEnv ? $"ENV: {CocApiClient.TokenEnvVar}" : CocApiClient.ConfigFileName;
        var baseText = string.Create(CultureInfo.InvariantCulture, $"{src} · {_cocApiPollMinutes}m poll");
        CocApiLastSyncLine = string.IsNullOrWhiteSpace(syncSuffix) ? baseText : $"{baseText} · {syncSuffix}";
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

    public async Task SyncAllCocApiAsync(bool saveConfigFirst = true)
    {
        if (_disposed || _isSyncingCocApi)
            return;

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
            ConfigureCocApiPollTimer(LivePollingEnabled);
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

        IsSyncingCocApi = true;
        SetCocApiStatus("SYNCING", "syncing", string.Create(CultureInfo.InvariantCulture, $"Syncing {targets.Count} account tag(s) over HTTPS (0 MB VM RAM)..."));

        var synced = 0;
        var failed = 0;
        CocApiResult? firstFailure = null;
        try
        {
            using var client = new CocApiClient(cfg);
            foreach (var (accountName, instanceDir, tag) in targets)
            {
                if (_disposed)
                    return;

                var result = await client.GetPlayerAsync(tag).ConfigureAwait(false);
                if (result.Success && result.Player is not null)
                {
                    CocApiClient.SaveCache(instanceDir, result.Player);
                    synced++;
                    continue;
                }

                failed++;
                firstFailure ??= result;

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

            if (_disposed)
                return;

            await RefreshLiveTelemetryAsync(queryLdPlayer: false).ConfigureAwait(false);

            PostToUi(() =>
            {
                if (_disposed)
                    return;

                var nowLocal = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                if (synced > 0 && failed == 0)
                {
                    SetCocApiStatus(
                        "API LIVE",
                        "live",
                        string.Create(CultureInfo.InvariantCulture, $"Synced {synced}/{targets.Count} accounts (0 MB VM RAM · timers preserved from village.json)."));
                    UpdateCocApiConfigMetaLine($"last sync {nowLocal}");
                    RecordEvent("ok", "coc-api", string.Create(CultureInfo.InvariantCulture, $"Synced {synced}/{targets.Count} account(s) via official CoC API (0 MB VM RAM)."));
                }
                else if (synced > 0 && firstFailure is not null)
                {
                    SetCocApiStatus(
                        "PARTIAL",
                        "warn",
                        string.Create(CultureInfo.InvariantCulture, $"Synced {synced}/{targets.Count}; error: {firstFailure.Message}"));
                    UpdateCocApiConfigMetaLine($"partial {nowLocal}");
                    RecordEvent("warn", "coc-api", firstFailure.Message);
                }
                else if (firstFailure is not null)
                {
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
                    SetCocApiStatus(badge, state, firstFailure.Message);
                    UpdateCocApiConfigMetaLine($"failed {nowLocal}");
                    RecordEvent(state == "error" ? "error" : "warn", "coc-api", firstFailure.Message);
                }
            });
        }
        finally
        {
            if (!_disposed)
                PostToUi(() => IsSyncingCocApi = false);
        }
    }

    private List<(string AccountName, string InstanceDir, string Tag)> CollectCocApiTargets()
    {
        var targets = new List<(string AccountName, string InstanceDir, string Tag)>();
        var root = _dataService.WorkspaceRoot;

        foreach (var tile in LiveAccounts)
        {
            var instDir = tile.InstanceDir;
            if (string.IsNullOrWhiteSpace(instDir) && !string.IsNullOrWhiteSpace(root))
            {
                instDir = tile.FarmNumber <= 1
                    ? root
                    : Path.Combine(root, "instances", tile.FarmNumber.ToString(CultureInfo.InvariantCulture));
            }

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
        _cocApiPollTimer?.Stop();
        _cocApiPollTimer = null;
    }
}
