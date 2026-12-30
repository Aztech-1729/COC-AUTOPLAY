using CocAutoplay.Core;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class AutonomousSchedulerTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private static SchedulerAccountState MakeAcc(
        int farm,
        string name,
        bool vm = false,
        bool worker = false,
        int active = 4,
        bool finished = false,
        int? minutesLeft = 120,
        bool full = false) => new(
            FarmNumber: farm,
            AccountName: name,
            LdPlayerIndex: farm - 1,
            VmRunning: vm,
            WorkerRunning: worker,
            ActiveNonHelperUpgrades: active,
            HasFinishedTimer: finished,
            SoonestEndUtc: minutesLeft is { } m ? BaseNow.AddMinutes(m) : null,
            ZeroStarLast10: 0,
            StoragesNearFull: full);

    [Fact]
    public void Disabled_ReturnsNone()
    {
        var sched = new AutonomousScheduler();
        var mem = new MemorySnapshot(16000, 8000, 50);
        var decision = sched.Evaluate([MakeAcc(1, "TRY AGAIN", finished: true)], mem, new SchedulerConfig(Enabled: false), BaseNow);
        Assert.Equal(SchedulerActionKind.None, decision.Action);
    }

    [Fact]
    public void LowRam_WaitsInsteadOfLaunching()
    {
        var sched = new AutonomousScheduler();
        var mem = new MemorySnapshot(16000, 1500, 91);
        var cfg = new SchedulerConfig(Enabled: true, MaxConcurrentVms: 1, MinFreeRamMb: 2200);
        var decision = sched.Evaluate([MakeAcc(2, "Rehaan", finished: true)], mem, cfg, BaseNow);
        Assert.Equal(SchedulerActionKind.WaitForRam, decision.Action);
    }

    [Fact]
    public void FinishedTimer_TakesPriorityOverSleepingAccounts()
    {
        var sched = new AutonomousScheduler();
        var mem = new MemorySnapshot(16000, 4096, 74);
        var cfg = new SchedulerConfig(Enabled: true, MaxConcurrentVms: 1, MinFreeRamMb: 2200);
        var decision = sched.Evaluate([
            MakeAcc(1, "TRY AGAIN", active: 4, finished: false, minutesLeft: 60),
            MakeAcc(2, "Rehaan", active: 4, finished: true, minutesLeft: -5),
            MakeAcc(3, "kitteN", active: 5, finished: false, minutesLeft: 240)
        ], mem, cfg, BaseNow);

        Assert.Equal(SchedulerActionKind.LaunchAccount, decision.Action);
        Assert.Equal(2, decision.FarmNumber);
        Assert.Equal("Rehaan", decision.AccountName);
    }

    [Fact]
    public void IdleVm_WithAutoQuit_ClosesToReclaimRam()
    {
        var sched = new AutonomousScheduler();
        var mem = new MemorySnapshot(16000, 2600, 84);
        var cfg = new SchedulerConfig(Enabled: true, MaxConcurrentVms: 1, MinFreeRamMb: 2200, AutoQuitVmAfterRun: true);
        var decision = sched.Evaluate([
            MakeAcc(1, "TRY AGAIN", vm: true, worker: false, active: 4, minutesLeft: 90),
            MakeAcc(2, "Rehaan", vm: false, worker: false, active: 4, finished: true)
        ], mem, cfg, BaseNow);

        Assert.Equal(SchedulerActionKind.QuitIdleVm, decision.Action);
        Assert.Equal(1, decision.FarmNumber);
    }

    [Fact]
    public void FullStoragesAndBusyBuilders_SleepsUntilTimerCompletes()
    {
        var sched = new AutonomousScheduler();
        var mem = new MemorySnapshot(16000, 5000, 68);
        var cfg = new SchedulerConfig(Enabled: true);
        var decision = sched.Evaluate([
            MakeAcc(4, "Abrar", active: 5, finished: false, minutesLeft: 180, full: true)
        ], mem, cfg, BaseNow);

        Assert.Equal(SchedulerActionKind.WaitForTimer, decision.Action);
        Assert.Equal(4, decision.FarmNumber);
        Assert.Equal(TimeSpan.FromMinutes(180), decision.WaitRemaining);
    }

    [Fact]
    public void CircuitBreaker_TripsAfterMaxFailuresAndUsesExponentialBackoff()
    {
        var sched = new AutonomousScheduler();
        var cfg = new SchedulerConfig(Enabled: true, MaxConsecutiveFailures: 3, BaseCooldownMinutes: 10);
        sched.RecordWorkerOutcome(3, false, "ADB 10061", BaseNow, cfg);
        sched.RecordWorkerOutcome(3, false, "ADB 10061", BaseNow.AddSeconds(10), cfg);
        Assert.False(sched.IsInCooldown(3, BaseNow.AddSeconds(11), out _));

        sched.RecordWorkerOutcome(3, false, "ADB 10061", BaseNow.AddSeconds(20), cfg);
        Assert.True(sched.IsInCooldown(3, BaseNow.AddMinutes(5), out var rem));
        Assert.True(rem > TimeSpan.FromMinutes(4));

        // 4th failure doubles cooldown to 20 minutes.
        sched.RecordWorkerOutcome(3, false, "ADB 10061", BaseNow.AddMinutes(11), cfg);
        Assert.True(sched.IsInCooldown(3, BaseNow.AddMinutes(25), out _));

        // Success resets the breaker.
        sched.RecordWorkerOutcome(3, true, null, BaseNow.AddMinutes(32), cfg);
        Assert.False(sched.IsInCooldown(3, BaseNow.AddMinutes(32), out _));
    }

    [Fact]
    public void SystemMemoryProbe_ReportsValidSnapshot()
    {
        var snap = SystemMemoryProbe.Instance.Capture();
        Assert.True(snap.TotalPhysicalMb > 0);
        Assert.True(snap.AvailablePhysicalMb >= 0);
        Assert.True(snap.AvailablePhysicalMb <= snap.TotalPhysicalMb);
    }
}
