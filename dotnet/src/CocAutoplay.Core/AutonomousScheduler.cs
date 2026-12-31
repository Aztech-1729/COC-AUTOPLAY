using System.Globalization;

namespace CocAutoplay.Core;

public sealed record SchedulerAccountState(
    int FarmNumber,
    string AccountName,
    int LdPlayerIndex,
    bool VmRunning,
    bool WorkerRunning,
    int ActiveNonHelperUpgrades,
    bool HasFinishedTimer,
    DateTimeOffset? SoonestEndUtc,
    int ZeroStarLast10,
    bool StoragesNearFull);

public sealed record SchedulerConfig(
    bool Enabled = false,
    int MaxConcurrentVms = 1,
    long MinFreeRamMb = 2200,
    bool AutoQuitVmAfterRun = true,
    int MaxConsecutiveFailures = 3,
    int BaseCooldownMinutes = 10);

public enum SchedulerActionKind
{
    None,
    WaitForRam,
    WaitForTimer,
    WaitForActiveRun,
    LaunchAccount,
    QuitIdleVm,
    CooldownSkipped
}

public sealed record SchedulerDecision(
    SchedulerActionKind Action,
    int FarmNumber,
    string AccountName,
    string Reason,
    TimeSpan? WaitRemaining = null);

public sealed class CircuitBreakerState
{
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? CooldownUntilUtc { get; set; }
    public string LastError { get; set; } = string.Empty;

    public bool IsTripped(DateTimeOffset nowUtc) =>
        CooldownUntilUtc is { } until && nowUtc < until;
}

/// <summary>
/// Pure, deterministic timer-driven 1-VM round-robin scheduler with RAM headroom gating
/// and per-account circuit breaking. Safe for low-memory hosts (15.6 GB RAM running LDPlayer).
/// Never launches VMs unless <see cref="SchedulerConfig.Enabled"/> is explicitly true.
/// </summary>
public sealed class AutonomousScheduler
{
    private const long MaxCooldownMinutes = 365L * 24L * 60L;

    private readonly Lock _lock = new();
    private readonly Dictionary<int, CircuitBreakerState> _breakers = [];
    private readonly Dictionary<int, DateTimeOffset> _lastFinishedUtc = [];

    public IReadOnlyDictionary<int, CircuitBreakerState> Breakers
    {
        get
        {
            lock (_lock)
            {
                return _breakers.ToDictionary(
                    static kv => kv.Key,
                    static kv => new CircuitBreakerState
                    {
                        ConsecutiveFailures = kv.Value.ConsecutiveFailures,
                        CooldownUntilUtc = kv.Value.CooldownUntilUtc,
                        LastError = kv.Value.LastError
                    });
            }
        }
    }

    public void RecordWorkerOutcome(int farmNumber, bool succeeded, string? reason, DateTimeOffset nowUtc, SchedulerConfig config)
    {
        lock (_lock)
        {
            if (!_breakers.TryGetValue(farmNumber, out var state))
            {
                state = new CircuitBreakerState();
                _breakers[farmNumber] = state;
            }

            _lastFinishedUtc[farmNumber] = nowUtc;

            if (succeeded)
            {
                state.ConsecutiveFailures = 0;
                state.CooldownUntilUtc = null;
                state.LastError = string.Empty;
                return;
            }

            state.ConsecutiveFailures++;
            state.LastError = reason ?? "Worker exited with error";
            if (state.ConsecutiveFailures >= Math.Max(1, config.MaxConsecutiveFailures))
            {
                var exponent = Math.Clamp(state.ConsecutiveFailures - config.MaxConsecutiveFailures, 0, 3);
                var minutes = Math.Min((long)Math.Max(1, config.BaseCooldownMinutes) * (1L << exponent), MaxCooldownMinutes);
                var maxAddMinutes = (DateTimeOffset.MaxValue - nowUtc).TotalMinutes;
                state.CooldownUntilUtc = minutes <= maxAddMinutes ? nowUtc.AddMinutes(minutes) : DateTimeOffset.MaxValue;
            }
        }
    }

    public void ResetBreaker(int farmNumber)
    {
        lock (_lock)
        {
            if (_breakers.TryGetValue(farmNumber, out var state))
            {
                state.ConsecutiveFailures = 0;
                state.CooldownUntilUtc = null;
                state.LastError = string.Empty;
            }
        }
    }

    public bool IsInCooldown(int farmNumber, DateTimeOffset nowUtc, out TimeSpan remaining)
    {
        lock (_lock)
        {
            if (_breakers.TryGetValue(farmNumber, out var state) && state.CooldownUntilUtc is { } until && nowUtc < until)
            {
                remaining = until - nowUtc;
                return true;
            }
        }

        remaining = TimeSpan.Zero;
        return false;
    }

    public SchedulerDecision Evaluate(
        IReadOnlyList<SchedulerAccountState> accounts,
        MemorySnapshot memory,
        SchedulerConfig config,
        DateTimeOffset nowUtc)
    {
        if (!config.Enabled)
            return new SchedulerDecision(SchedulerActionKind.None, 0, string.Empty, "Autonomous mode off");

        if (accounts.Count == 0)
            return new SchedulerDecision(SchedulerActionKind.None, 0, string.Empty, "No accounts configured");

        var maxVms = Math.Clamp(config.MaxConcurrentVms, 1, 4);
        var runningVms = accounts.Where(static a => a.VmRunning).ToList();
        var runningWorkers = accounts.Where(static a => a.WorkerRunning).ToList();

        // 1. Reclaim RAM from idle VMs first when AutoQuitVmAfterRun is on and no worker is using them.
        if (config.AutoQuitVmAfterRun)
        {
            SchedulerAccountState? idleVm;
            lock (_lock)
            {
                idleVm = runningVms.FirstOrDefault(a =>
                    !a.WorkerRunning &&
                    (!_lastFinishedUtc.TryGetValue(a.FarmNumber, out var finished) || (nowUtc - finished).TotalSeconds >= 10));
            }
            if (idleVm is not null && (runningVms.Count > maxVms || !memory.HasHeadroom(config.MinFreeRamMb) || runningWorkers.Count == 0))
            {
                return new SchedulerDecision(
                    SchedulerActionKind.QuitIdleVm,
                    idleVm.FarmNumber,
                    idleVm.AccountName,
                    string.Create(CultureInfo.InvariantCulture, $"Closing idle VM for {idleVm.AccountName} to free RAM ({memory.AvailableGb:0.0} GB free)"));
            }
        }

        // 2. Respect concurrency cap.
        if (runningWorkers.Count >= maxVms)
        {
            var current = runningWorkers[0];
            return new SchedulerDecision(
                SchedulerActionKind.WaitForActiveRun,
                current.FarmNumber,
                current.AccountName,
                string.Create(CultureInfo.InvariantCulture, $"Running {current.AccountName} ({runningWorkers.Count}/{maxVms} slot)"));
        }

        // 3. Enforce RAM headroom before booting a new emulator.
        if (!memory.HasHeadroom(config.MinFreeRamMb))
        {
            return new SchedulerDecision(
                SchedulerActionKind.WaitForRam,
                0,
                string.Empty,
                string.Create(CultureInfo.InvariantCulture, $"RAM guard paused: {memory.AvailableGb:0.0} GB free < {config.MinFreeRamMb / 1024.0:0.0} GB required"));
        }

        // 4. Filter out accounts currently in circuit-breaker cooldown or already running.
        var ready = new List<SchedulerAccountState>();
        var sleeping = new List<(SchedulerAccountState Account, TimeSpan Wait)>();
        var cooled = new List<(SchedulerAccountState Account, TimeSpan Wait)>();

        foreach (var acc in accounts)
        {
            if (acc.WorkerRunning)
                continue;

            if (IsInCooldown(acc.FarmNumber, nowUtc, out var cd))
            {
                cooled.Add((acc, cd));
                continue;
            }

            // Skip futile raids when storages are already full and all tracked builders are busy.
            if (acc.StoragesNearFull && !acc.HasFinishedTimer && acc.ActiveNonHelperUpgrades > 0)
            {
                var wait = acc.SoonestEndUtc is { } end && end > nowUtc ? end - nowUtc : TimeSpan.FromMinutes(30);
                sleeping.Add((acc, wait));
                continue;
            }

            if (acc.HasFinishedTimer || acc.ActiveNonHelperUpgrades == 0)
            {
                ready.Add(acc);
            }
            else if (acc.SoonestEndUtc is { } endUtc)
            {
                if (endUtc <= nowUtc)
                    ready.Add(acc);
                else
                    sleeping.Add((acc, endUtc - nowUtc));
            }
        }

        if (ready.Count > 0)
        {
            // Prefer finished-timer accounts, then least-recently-run (true round-robin), then lowest farm index.
            SchedulerAccountState next;
            lock (_lock)
            {
                next = ready
                    .OrderByDescending(static a => a.HasFinishedTimer)
                    .ThenBy(a => _lastFinishedUtc.TryGetValue(a.FarmNumber, out var ts) ? ts : DateTimeOffset.MinValue)
                    .ThenBy(static a => a.FarmNumber)
                    .First();
            }

            var why = next.HasFinishedTimer
                ? $"{next.AccountName} has a finished timer — waking now"
                : $"{next.AccountName} has free builder slot(s) — waking now";

            return new SchedulerDecision(SchedulerActionKind.LaunchAccount, next.FarmNumber, next.AccountName, why);
        }

        if (sleeping.Count > 0)
        {
            var soonest = sleeping.OrderBy(static s => s.Wait).First();
            return new SchedulerDecision(
                SchedulerActionKind.WaitForTimer,
                soonest.Account.FarmNumber,
                soonest.Account.AccountName,
                $"Next wake: {soonest.Account.AccountName}",
                soonest.Wait);
        }

        if (cooled.Count > 0)
        {
            var nextCd = cooled.OrderBy(static c => c.Wait).First();
            return new SchedulerDecision(
                SchedulerActionKind.CooldownSkipped,
                nextCd.Account.FarmNumber,
                nextCd.Account.AccountName,
                $"Circuit breaker active on {nextCd.Account.AccountName}",
                nextCd.Wait);
        }

        return new SchedulerDecision(SchedulerActionKind.None, 0, string.Empty, "All accounts idle");
    }
}
