namespace CocAutoplay.Engine;

public enum FarmRunState
{
    Idle,
    Starting,
    Running,
    Paused,
    Stopping,
    Stopped,
    Faulted
}

public sealed record FarmStateSnapshot(
    string FarmName,
    FarmRunState State,
    string Status,
    int CycleCount,
    int ConsecutiveFailures,
    DateTimeOffset? LastUpdateUtc,
    string? LastError);

/// <summary>
/// Execution context handed to each farm cycle inside <see cref="FarmRunner"/>.
/// </summary>
public sealed class FarmContext
{
    private readonly Func<bool> _isPaused;
    private readonly Func<CancellationToken, Task> _waitIfPaused;
    private readonly Action<string> _reportStatus;

    public string FarmName { get; }
    public bool IsPaused => _isPaused();

    internal FarmContext(
        string farmName,
        Func<bool> isPaused,
        Func<CancellationToken, Task> waitIfPaused,
        Action<string> reportStatus)
    {
        FarmName = farmName;
        _isPaused = isPaused;
        _waitIfPaused = waitIfPaused;
        _reportStatus = reportStatus;
    }

    /// <summary>
    /// Waits asynchronously while the farm is paused, resuming immediately when unpaused or cancelled.
    /// </summary>
    public Task WaitIfPausedAsync(CancellationToken cancellationToken = default) =>
        _waitIfPaused(cancellationToken);

    /// <summary>
    /// Publishes a live human-readable status message for this farm.
    /// </summary>
    public void ReportStatus(string status) => _reportStatus(status ?? string.Empty);
}

/// <summary>
/// Async multi-farm orchestrator managing per-farm cancellation tokens, pause/resume gates,
/// retry backoff, watcher/history cleanup, and live <see cref="StatusChanged"/> notifications.
/// </summary>
public sealed class FarmRunner : IAsyncDisposable
{
    public static readonly TimeSpan DefaultBaseBackoff = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultCycleDelay = TimeSpan.FromMilliseconds(200);
    public const int DefaultMaxConsecutiveFailures = 5;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, FarmEntry> _farms = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public TimeSpan BaseBackoff { get; }
    public TimeSpan MaxBackoff { get; }
    public int MaxConsecutiveFailures { get; }

    /// <summary>
    /// Raised outside internal locks whenever a farm's state or status text changes.
    /// Arguments: <c>(farmName, status)</c>.
    /// </summary>
    public event Action<string, string>? StatusChanged;

    public FarmRunner(
        TimeSpan? baseBackoff = null,
        TimeSpan? maxBackoff = null,
        int maxConsecutiveFailures = DefaultMaxConsecutiveFailures)
    {
        var baseDelay = baseBackoff ?? DefaultBaseBackoff;
        var maxDelay = maxBackoff ?? DefaultMaxBackoff;
        if (baseDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseBackoff), "Base backoff cannot be negative.");
        }
        if (maxDelay < baseDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBackoff), "Max backoff cannot be less than base backoff.");
        }
        if (maxConsecutiveFailures < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConsecutiveFailures), "Max consecutive failures cannot be negative.");
        }

        BaseBackoff = baseDelay;
        MaxBackoff = maxDelay;
        MaxConsecutiveFailures = maxConsecutiveFailures;
    }

    /// <summary>
    /// Snapshot of all tracked farms keyed by farm name.
    /// </summary>
    public IReadOnlyDictionary<string, FarmStateSnapshot> ActiveStates
    {
        get
        {
            lock (_lock)
            {
                var copy = new Dictionary<string, FarmStateSnapshot>(_farms.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var (name, entry) in _farms)
                {
                    copy[name] = entry.ToSnapshot();
                }
                return copy;
            }
        }
    }

    public FarmStateSnapshot? GetState(string farmName)
    {
        if (string.IsNullOrWhiteSpace(farmName))
        {
            return null;
        }

        lock (_lock)
        {
            return _farms.TryGetValue(farmName.Trim(), out var entry) ? entry.ToSnapshot() : null;
        }
    }

    /// <summary>
    /// Starts a farm loop running <paramref name="runCycleAsync"/> repeatedly until stopped or faulted.
    /// Guarantees <paramref name="cleanupAsync"/> executes inside <c>finally</c>.
    /// </summary>
    public void StartFarm(
        string farmName,
        Func<FarmContext, CancellationToken, Task> runCycleAsync,
        Func<ValueTask>? cleanupAsync = null,
        TimeSpan? cycleDelay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(farmName);
        ArgumentNullException.ThrowIfNull(runCycleAsync);

        var key = farmName.Trim();
        var effectiveDelay = cycleDelay ?? DefaultCycleDelay;
        if (effectiveDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cycleDelay), "Cycle delay cannot be negative.");
        }

        FarmEntry entry;
        CancellationTokenSource? oldCtsToDispose = null;
        Task? oldLoopTask = null;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_farms.TryGetValue(key, out var existing))
            {
                if (IsActiveState(existing.State))
                {
                    throw new InvalidOperationException($"Farm '{key}' is already active (state: {existing.State}).");
                }
                oldCtsToDispose = existing.TakeCtsForDisposal();
                oldLoopTask = existing.LoopTask;
            }

            entry = new FarmEntry(key);
            entry.State = FarmRunState.Starting;
            entry.Status = "Starting";
            entry.LastUpdateUtc = DateTimeOffset.UtcNow;
            _farms[key] = entry;

            var token = entry.Cts.Token;
            var context = new FarmContext(
                key,
                () => IsEntryPaused(entry),
                ct => WaitIfEntryPausedAsync(entry, ct),
                status => UpdateEntryStatus(entry, status));

            entry.LoopTask = Task.Run(() => RunLoopAsync(entry, context, runCycleAsync, cleanupAsync, effectiveDelay, token), CancellationToken.None);
        }

        // Defer disposal until the prior loop task exits completely (past its final EmitStatus).
        DisposeCtsAfterTask(oldCtsToDispose, oldLoopTask);
        EmitStatus(key, "Starting");
    }

    /// <summary>
    /// Starts a farm loop wired to a <see cref="GameSession"/>, always stopping the session's
    /// <see cref="FrameWatcher"/> in <c>finally</c> (and optionally disposing the entire session).
    /// </summary>
    public void StartFarm(
        string farmName,
        GameSession session,
        Func<GameSession, FarmContext, CancellationToken, Task> runCycleAsync,
        TimeSpan? cycleDelay = null,
        bool disposeSessionOnStop = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(runCycleAsync);

        StartFarm(
            farmName,
            (ctx, ct) => runCycleAsync(session, ctx, ct),
            async () =>
            {
                try
                {
                    await session.Watcher.StopAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (disposeSessionOnStop)
                    {
                        session.Dispose();
                    }
                }
            },
            cycleDelay);
    }

    /// <summary>
    /// Pauses a starting or running farm cleanly between/inside cycles.
    /// </summary>
    public bool PauseFarm(string farmName)
    {
        if (string.IsNullOrWhiteSpace(farmName))
        {
            return false;
        }

        var key = farmName.Trim();
        bool changed = false;

        lock (_lock)
        {
            if (!_farms.TryGetValue(key, out var entry))
            {
                return false;
            }
            if (entry.State is FarmRunState.Starting or FarmRunState.Running)
            {
                entry.State = FarmRunState.Paused;
                entry.Status = "Paused";
                entry.LastUpdateUtc = DateTimeOffset.UtcNow;
                entry.PauseGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                changed = true;
            }
        }

        if (changed)
        {
            EmitStatus(key, "Paused");
        }
        return changed;
    }

    /// <summary>
    /// Resumes a paused farm immediately.
    /// </summary>
    public bool ResumeFarm(string farmName)
    {
        if (string.IsNullOrWhiteSpace(farmName))
        {
            return false;
        }

        var key = farmName.Trim();
        TaskCompletionSource<bool>? gateToOpen = null;

        lock (_lock)
        {
            if (!_farms.TryGetValue(key, out var entry) || entry.State != FarmRunState.Paused)
            {
                return false;
            }

            entry.State = FarmRunState.Running;
            entry.Status = "Running";
            entry.LastUpdateUtc = DateTimeOffset.UtcNow;
            gateToOpen = entry.PauseGate;
            entry.PauseGate = null;
        }

        gateToOpen?.TrySetResult(true);
        EmitStatus(key, "Running");
        return true;
    }

    /// <summary>
    /// Cancels and awaits a farm until it completes cleanup and transitions to <see cref="FarmRunState.Stopped"/>.
    /// </summary>
    public async Task StopFarm(string farmName, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(farmName))
        {
            return;
        }

        var key = farmName.Trim();
        FarmEntry? entry;
        TaskCompletionSource<bool>? gateToOpen = null;
        CancellationTokenSource? cts = null;
        Task? loopTask = null;

        var emittedStopping = false;

        lock (_lock)
        {
            if (!_farms.TryGetValue(key, out entry))
            {
                return;
            }

            if (IsActiveState(entry.State))
            {
                entry.State = FarmRunState.Stopping;
                entry.Status = "Stopping";
                entry.LastUpdateUtc = DateTimeOffset.UtcNow;
                gateToOpen = entry.PauseGate;
                entry.PauseGate = null;
                emittedStopping = true;
            }
            cts = entry.Cts;
            loopTask = entry.LoopTask;
        }

        if (emittedStopping)
        {
            EmitStatus(key, "Stopping");
        }
        gateToOpen?.TrySetResult(true);

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (loopTask is not null)
        {
            var limit = timeout ?? TimeSpan.FromSeconds(5);
            try
            {
                await loopTask.WaitAsync(limit).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        CancellationTokenSource? ctsToDispose = null;
        Task? pendingTask = null;
        lock (_lock)
        {
            ctsToDispose = entry.TakeCtsForDisposal();
            pendingTask = entry.LoopTask;
        }
        DisposeCtsAfterTask(ctsToDispose, pendingTask);
    }

    public async ValueTask DisposeAsync()
    {
        string[] names;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            names = [.. _farms.Keys];
        }

        await Task.WhenAll(names.Select(name => StopFarm(name))).ConfigureAwait(false);

        List<(CancellationTokenSource Cts, Task? LoopTask)> remaining = [];
        lock (_lock)
        {
            foreach (var entry in _farms.Values)
            {
                var cts = entry.TakeCtsForDisposal();
                if (cts is not null)
                {
                    remaining.Add((cts, entry.LoopTask));
                }
            }
            _farms.Clear();
        }

        foreach (var (cts, loopTask) in remaining)
        {
            DisposeCtsAfterTask(cts, loopTask);
        }
    }

    private async Task RunLoopAsync(
        FarmEntry entry,
        FarmContext context,
        Func<FarmContext, CancellationToken, Task> runCycleAsync,
        Func<ValueTask>? cleanupAsync,
        TimeSpan cycleDelay,
        CancellationToken cancellationToken)
    {
        bool faulted = false;
        string? faultError = null;

        try
        {
            bool transitionToRunning;
            lock (_lock)
            {
                transitionToRunning = entry.State == FarmRunState.Starting;
                if (transitionToRunning)
                {
                    entry.State = FarmRunState.Running;
                    entry.Status = "Running";
                    entry.LastUpdateUtc = DateTimeOffset.UtcNow;
                }
            }
            if (transitionToRunning)
            {
                EmitStatus(entry.FarmName, "Running");
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                await context.WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    await runCycleAsync(context, cancellationToken).ConfigureAwait(false);
                    lock (_lock)
                    {
                        entry.CycleCount++;
                        entry.ConsecutiveFailures = 0;
                        entry.LastError = null;
                        entry.LastUpdateUtc = DateTimeOffset.UtcNow;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    int failures;
                    lock (_lock)
                    {
                        entry.ConsecutiveFailures++;
                        failures = entry.ConsecutiveFailures;
                        entry.LastError = ex.Message;
                        entry.Status = $"Retrying after error ({failures}): {ex.Message}";
                        entry.LastUpdateUtc = DateTimeOffset.UtcNow;
                    }

                    EmitStatus(entry.FarmName, $"Retrying after error ({failures}): {ex.Message}");

                    if (MaxConsecutiveFailures > 0 && failures >= MaxConsecutiveFailures)
                    {
                        faulted = true;
                        faultError = ex.Message;
                        break;
                    }

                    var backoff = ComputeBackoff(failures);
                    if (backoff > TimeSpan.Zero)
                    {
                        await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                    }
                    continue;
                }

                if (cycleDelay > TimeSpan.Zero)
                {
                    await Task.Delay(cycleDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop path.
        }
        catch (Exception ex)
        {
            faulted = true;
            faultError = ex.Message;
        }
        finally
        {
            if (cleanupAsync is not null)
            {
                try
                {
                    await cleanupAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Cleanup errors must not obscure farm completion state.
                }
            }

            TaskCompletionSource<bool>? gateToOpen;
            string finalStatus;
            lock (_lock)
            {
                gateToOpen = entry.PauseGate;
                entry.PauseGate = null;
                if (faulted)
                {
                    entry.State = FarmRunState.Faulted;
                    entry.LastError = faultError;
                    finalStatus = $"Faulted: {faultError}";
                }
                else
                {
                    entry.State = FarmRunState.Stopped;
                    finalStatus = "Stopped";
                }
                entry.Status = finalStatus;
                entry.LastUpdateUtc = DateTimeOffset.UtcNow;
            }

            gateToOpen?.TrySetResult(true);
            EmitStatus(entry.FarmName, finalStatus);
        }
    }

    private TimeSpan ComputeBackoff(int consecutiveFailures)
    {
        if (BaseBackoff <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var shift = Math.Clamp(consecutiveFailures - 1, 0, 20);
        var scaledMs = BaseBackoff.TotalMilliseconds * (1L << shift);
        var cappedMs = Math.Min(scaledMs, MaxBackoff.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(cappedMs);
    }

    private bool IsEntryPaused(FarmEntry entry)
    {
        lock (_lock)
        {
            return entry.State == FarmRunState.Paused;
        }
    }

    private async Task WaitIfEntryPausedAsync(FarmEntry entry, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task? gateTask;
            lock (_lock)
            {
                if (entry.State != FarmRunState.Paused || entry.PauseGate is null)
                {
                    return;
                }
                gateTask = entry.PauseGate.Task;
            }

            await gateTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void UpdateEntryStatus(FarmEntry entry, string status)
    {
        lock (_lock)
        {
            entry.Status = status;
            entry.LastUpdateUtc = DateTimeOffset.UtcNow;
        }
        EmitStatus(entry.FarmName, status);
    }

    private void EmitStatus(string farmName, string status)
    {
        var handler = StatusChanged;
        if (handler is null)
        {
            return;
        }

        foreach (Action<string, string> listener in handler.GetInvocationList())
        {
            try
            {
                listener(farmName, status);
            }
            catch
            {
                // UI listener faults must never destabilize farm orchestration.
            }
        }
    }

    private static void DisposeCtsAfterTask(CancellationTokenSource? cts, Task? loopTask)
    {
        if (cts is null)
        {
            return;
        }

        if (loopTask is null || loopTask.IsCompleted)
        {
            cts.Dispose();
            return;
        }

        _ = loopTask.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static bool IsActiveState(FarmRunState state) =>
        state is FarmRunState.Starting or FarmRunState.Running or FarmRunState.Paused or FarmRunState.Stopping;

    private sealed class FarmEntry(string farmName)
    {
        public string FarmName { get; } = farmName;
        public CancellationTokenSource Cts { get; private set; } = new();
        public Task? LoopTask { get; set; }
        public TaskCompletionSource<bool>? PauseGate { get; set; }
        public FarmRunState State { get; set; } = FarmRunState.Idle;
        public string Status { get; set; } = "Idle";
        public int CycleCount { get; set; }
        public int ConsecutiveFailures { get; set; }
        public DateTimeOffset? LastUpdateUtc { get; set; }
        public string? LastError { get; set; }

        public CancellationTokenSource? TakeCtsForDisposal()
        {
            var cts = Cts;
            Cts = null!;
            return cts;
        }

        public FarmStateSnapshot ToSnapshot() =>
            new(FarmName, State, Status, CycleCount, ConsecutiveFailures, LastUpdateUtc, LastError);
    }
}
