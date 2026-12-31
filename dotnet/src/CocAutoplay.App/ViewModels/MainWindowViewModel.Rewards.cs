using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CocAutoplay.App.Services;

namespace CocAutoplay.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly List<RewardItemModel> _allRewards = [];
    private RelayCommand? _refreshRewardsCommand;
    private RelayCommand? _setRewardsFilterCommand;
    private string _rewardsFilter = "all";
    private bool _isLoadingRewards;
    private bool _rewardsFetchedOnce;
    private string _rewardsStatusLine = "Click Refresh Feed to check active free Supercell rewards (zero keys needed).";
    private string _rewardsFeedUpdatedText = string.Empty;

    public ObservableCollection<RewardItemModel> FilteredRewards { get; } = [];

    public RelayCommand RefreshRewardsCommand => _refreshRewardsCommand ??= new RelayCommand(() => _ = RefreshRewardsAsync(), () => !IsLoadingRewards);
    public RelayCommand SetRewardsFilterCommand => _setRewardsFilterCommand ??= new RelayCommand(p =>
    {
        if (p is string mode && !string.IsNullOrWhiteSpace(mode))
            SetRewardsFilter(mode);
    });

    public bool IsLoadingRewards
    {
        get => _isLoadingRewards;
        private set
        {
            if (!SetProperty(ref _isLoadingRewards, value))
                return;
            OnPropertyChanged(nameof(RewardsRefreshText));
            RefreshRewardsCommand.RaiseCanExecuteChanged();
        }
    }

    public string RewardsRefreshText => IsLoadingRewards ? "Loading..." : "Refresh Feed";
    public string RewardsStatusLine
    {
        get => _rewardsStatusLine;
        private set
        {
            if (SetProperty(ref _rewardsStatusLine, value))
                OnPropertyChanged(nameof(HasRewardsStatusLine));
        }
    }
    public bool HasRewardsStatusLine => !string.IsNullOrEmpty(_rewardsStatusLine);
    public string RewardsFeedUpdatedText => _rewardsFeedUpdatedText;
    public int RewardsTotalCount => _allRewards.Count;
    public bool HasRewardsCount => _allRewards.Count > 0;
    public string RewardsNavCountText => _allRewards.Count.ToString(CultureInfo.InvariantCulture);
    public string RewardsCountBadge => _allRewards.Count == 1
        ? "1 ACTIVE"
        : $"{_allRewards.Count.ToString(CultureInfo.InvariantCulture)} ACTIVE";
    public string RewardsVoucherCountLabel => $"Vouchers ({_allRewards.Count(static r => r.Kind == "voucher").ToString(CultureInfo.InvariantCulture)})";
    public string RewardsStoreCountLabel => $"Store Gifts ({_allRewards.Count(static r => r.Kind == "store_gift").ToString(CultureInfo.InvariantCulture)})";
    public string RewardsAllCountLabel => $"All ({_allRewards.Count.ToString(CultureInfo.InvariantCulture)})";
    public bool IsRewardsEmpty => FilteredRewards.Count == 0;
    public bool IsRewardsFilterAll => _rewardsFilter == "all";
    public bool IsRewardsFilterVoucher => _rewardsFilter == "voucher";
    public bool IsRewardsFilterStore => _rewardsFilter == "store_gift";

    private void SetRewardsFilter(string mode)
    {
        _rewardsFilter = mode;
        OnPropertyChanged(nameof(IsRewardsFilterAll));
        OnPropertyChanged(nameof(IsRewardsFilterVoucher));
        OnPropertyChanged(nameof(IsRewardsFilterStore));
        ApplyRewardsFilter();
    }

    private void ApplyRewardsFilter()
    {
        FilteredRewards.Clear();
        foreach (var item in _allRewards)
        {
            if (_rewardsFilter == "all" || string.Equals(item.Kind, _rewardsFilter, StringComparison.OrdinalIgnoreCase))
                FilteredRewards.Add(item);
        }
        OnPropertyChanged(nameof(IsRewardsEmpty));
        OnPropertyChanged(nameof(RewardsTotalCount));
        OnPropertyChanged(nameof(HasRewardsCount));
        OnPropertyChanged(nameof(RewardsNavCountText));
        OnPropertyChanged(nameof(RewardsCountBadge));
        OnPropertyChanged(nameof(RewardsAllCountLabel));
        OnPropertyChanged(nameof(RewardsVoucherCountLabel));
        OnPropertyChanged(nameof(RewardsStoreCountLabel));
    }

    public void LoadRewardsItems(IReadOnlyList<RewardItemModel> items, string? updatedAt = null)
    {
        _allRewards.Clear();
        _allRewards.AddRange(items);
        _rewardsFeedUpdatedText = string.IsNullOrWhiteSpace(updatedAt) ? string.Empty : $"Feed updated {updatedAt}";
        OnPropertyChanged(nameof(RewardsFeedUpdatedText));
        ApplyRewardsFilter();
        var vouchers = _allRewards.Count(static r => r.Kind == "voucher");
        var stores = _allRewards.Count(static r => r.Kind == "store_gift");
        RewardsStatusLine = $"Showing {_allRewards.Count.ToString(CultureInfo.InvariantCulture)} active free reward(s) · {vouchers.ToString(CultureInfo.InvariantCulture)} voucher(s), {stores.ToString(CultureInfo.InvariantCulture)} Store gift(s) · allowlisted Supercell URLs only.";
    }

    private void EnsureRewardsLoadedIfLive()
    {
        if (!_rewardsFetchedOnce && LivePollingEnabled && !IsLoadingRewards)
            _ = RefreshRewardsAsync();
    }

    public async Task RefreshRewardsAsync()
    {
        if (IsLoadingRewards)
            return;
        IsLoadingRewards = true;
        _rewardsFetchedOnce = true;
        RewardsStatusLine = "Fetching active free links from BilinP/coc-rewards...";
        try
        {
            var (items, updatedAt, err) = await RewardsService.FetchAsync().ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (err is not null && items.Count == 0)
                {
                    RewardsStatusLine = err;
                    return;
                }
                LoadRewardsItems(items, updatedAt);
                RecordEvent("info", "rewards", $"Synced {items.Count.ToString(CultureInfo.InvariantCulture)} free reward link(s) from coc-rewards.");
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => IsLoadingRewards = false);
        }
    }
}
