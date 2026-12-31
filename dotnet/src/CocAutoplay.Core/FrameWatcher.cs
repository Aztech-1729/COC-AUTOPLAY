using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace CocAutoplay.Core;

public sealed class WatchInterruptedException : Exception
{
    public InterruptEvent Event { get; }

    public WatchInterruptedException(InterruptEvent ev)
        : base(ev.Reason)
    {
        Event = ev;
    }
}

/// <summary>
/// Decoupled background perception watcher that monitors foreground package and frame stream
/// without blocking the action loop, waking waiters immediately on interrupts.
/// Mirrors <c>farmbot/watcher.py</c>.
/// </summary>
public sealed class FrameWatcher : IDisposable
{
    public const string InterruptForeground = "foreground_lost";
    public const string InterruptBattleEnded = "battle_ended";
    public const string InterruptPopupOverlay = "popup_overlay";
    public const string InterruptStreamLost = "stream_lost";
    public const string PlayStorePackage = "com.android.vending";

    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);
    public const int DefaultMaxFrameErrors = 3;
    public const int DefaultChangeThreshold = 25;

    private readonly string _package;
    private readonly Func<CancellationToken, Task<byte[]?>>? _getFrame;
    private readonly Func<CancellationToken, Task<string?>>? _getForeground;
    private readonly Func<byte[], InterruptEvent?>? _classifier;
    private readonly Func<double> _clock;
    private readonly Lock _lock = new();
    private readonly List<Action<InterruptEvent>> _subscribers = [];
    private Action<InterruptEvent>[] _subscriberSnapshot = [];

    private CancellationTokenSource _interruptCts = new();
    private TaskCompletionSource<InterruptEvent> _interruptTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _runCts;
    private Task? _loopTask;
    private InterruptEvent? _latest;
    private int _frameErrors;
    private string _lastPackage;
    private long _generation;
    private bool _disposed;

    public string Package => _package;
    public TimeSpan PollInterval { get; }
    public int MaxFrameErrors { get; }

    public FrameWatcher(
        string package = "",
        Func<CancellationToken, Task<byte[]?>>? getFrame = null,
        Func<CancellationToken, Task<string?>>? getForeground = null,
        Func<byte[], InterruptEvent?>? classifier = null,
        TimeSpan? pollInterval = null,
        int maxFrameErrors = DefaultMaxFrameErrors,
        Func<double>? clock = null)
    {
        var interval = pollInterval ?? DefaultPollInterval;
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(pollInterval), "pollInterval must be positive.");
        }
        if (maxFrameErrors < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFrameErrors), "maxFrameErrors must be at least 1.");
        }

        _package = package ?? "";
        _lastPackage = _package;
        _getFrame = getFrame;
        _getForeground = getForeground;
        _classifier = classifier;
        PollInterval = interval;
        MaxFrameErrors = maxFrameErrors;
        _clock = clock ?? MonotonicSeconds;
    }

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _loopTask is { IsCompleted: false };
            }
        }
    }

    public bool ShouldAbort
    {
        get
        {
            lock (_lock)
            {
                return _latest is not null || _interruptCts.IsCancellationRequested;
            }
        }
    }

    public CancellationToken InterruptToken
    {
        get
        {
            lock (_lock)
            {
                return _interruptCts.Token;
            }
        }
    }

    public InterruptEvent? LatestInterrupt
    {
        get
        {
            lock (_lock)
            {
                return _latest;
            }
        }
    }

    public FrameWatcher Start()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loopTask is { IsCompleted: false })
            {
                return this;
            }
            _runCts?.Dispose();
            _runCts = new CancellationTokenSource();
            var token = _runCts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
        }
        return this;
    }

    public async Task StopAsync(TimeSpan? timeout = null)
    {
        CancellationTokenSource? runCts;
        Task? loopTask;
        lock (_lock)
        {
            runCts = _runCts;
            loopTask = _loopTask;
            _runCts = null;
            _loopTask = null;
        }

        if (runCts is not null)
        {
            try
            {
                await runCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (loopTask is not null)
        {
            var waitLimit = timeout ?? TimeSpan.FromSeconds(2);
            try
            {
                await loopTask.WaitAsync(waitLimit).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        runCts?.Dispose();
    }

    public IDisposable Subscribe(Action<InterruptEvent> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_lock)
        {
            if (!_subscribers.Contains(callback))
            {
                _subscribers.Add(callback);
                _subscriberSnapshot = [.. _subscribers];
            }
        }
        return new Subscription(this, callback);
    }

    public void Unsubscribe(Action<InterruptEvent> callback)
    {
        if (callback is null)
        {
            return;
        }
        lock (_lock)
        {
            if (_subscribers.Remove(callback))
            {
                _subscriberSnapshot = _subscribers.Count == 0 ? [] : [.. _subscribers];
            }
        }
    }

    public InterruptEvent? ClearInterrupt()
    {
        CancellationTokenSource oldCts;
        InterruptEvent? previous;
        lock (_lock)
        {
            previous = _latest;
            _latest = null;
            Volatile.Write(ref _frameErrors, 0);
            _generation++;
            oldCts = _interruptCts;
            _interruptCts = new CancellationTokenSource();
            _interruptTcs = new TaskCompletionSource<InterruptEvent>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }
        oldCts.Dispose();
        return previous;
    }

    public void ThrowIfInterrupted()
    {
        InterruptEvent? ev;
        bool aborted;
        string pkg;
        lock (_lock)
        {
            ev = _latest;
            aborted = _interruptCts.IsCancellationRequested;
            pkg = _lastPackage;
        }
        if (ev is not null)
        {
            throw new WatchInterruptedException(ev);
        }
        if (aborted)
        {
            throw new WatchInterruptedException(new InterruptEvent(
                Kind: "manual",
                Reason: "watcher interrupt event was set",
                Package: pkg,
                Timestamp: _clock()));
        }
    }

    public bool TrySignalInterrupt(InterruptEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        long gen;
        lock (_lock)
        {
            gen = _generation;
        }
        return Emit(ev, gen);
    }

    public async Task<InterruptEvent?> WaitForInterruptAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        Task<InterruptEvent> waitTask;
        InterruptEvent? existing;
        lock (_lock)
        {
            existing = _latest;
            waitTask = _interruptTcs.Task;
        }
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await waitTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return LatestInterrupt;
        }
    }

    public async Task<InterruptEvent?> PollOnceAsync(CancellationToken cancellationToken = default)
    {
        long gen;
        string currentPackage;
        lock (_lock)
        {
            gen = _generation;
            currentPackage = _lastPackage;
        }

        if (_getForeground is not null)
        {
            string? front = null;
            try
            {
                front = await _getForeground(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch
            {
                front = null;
            }

            if (!string.IsNullOrEmpty(front))
            {
                if (!string.Equals(front, currentPackage, StringComparison.Ordinal))
                {
                    currentPackage = front;
                    lock (_lock)
                    {
                        _lastPackage = front;
                    }
                }

                if (_package.Length > 0 && !string.Equals(front, _package, StringComparison.Ordinal))
                {
                    var fgEvent = new InterruptEvent(
                        Kind: InterruptForeground,
                        Reason: ForegroundReason(front, _package),
                        Package: front,
                        Timestamp: _clock());
                    return Emit(fgEvent, gen) ? fgEvent : null;
                }
            }
        }

        if (_getFrame is null)
        {
            return null;
        }

        byte[]? frame;
        try
        {
            frame = await _getFrame(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            return HandleFrameFailure(
                $"frame stream error: {ex.GetType().Name}: {ex.Message}",
                currentPackage,
                gen);
        }

        if (frame is null)
        {
            return HandleFrameFailure("frame stream returned null", currentPackage, gen);
        }

        if (Volatile.Read(ref _frameErrors) != 0)
        {
            lock (_lock)
            {
                if (_generation == gen)
                {
                    Volatile.Write(ref _frameErrors, 0);
                }
            }
        }

        if (_classifier is null)
        {
            return null;
        }

        InterruptEvent? classified;
        try
        {
            classified = _classifier(frame);
        }
        catch
        {
            return null;
        }

        if (classified is null)
        {
            return null;
        }

        var normalized = classified.Timestamp > 0.0
            ? classified
            : classified with { Timestamp = _clock(), Package = string.IsNullOrEmpty(classified.Package) ? currentPackage : classified.Package };
        return Emit(normalized, gen) ? normalized : null;
    }

    public static double ComputeFrameChangeRatio(
        ReadOnlySpan<byte> before,
        ReadOnlySpan<byte> after,
        int threshold = DefaultChangeThreshold)
    {
        if (threshold < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(threshold), "threshold must be non-negative.");
        }
        if (before.IsEmpty || after.IsEmpty)
        {
            return before.IsEmpty && after.IsEmpty ? 0.0 : 1.0;
        }
        if (before.Length != after.Length)
        {
            return 1.0;
        }
        if (threshold >= byte.MaxValue)
        {
            return 0.0;
        }

        long changed = 0;
        var i = 0;
        var length = before.Length;

        if (Vector.IsHardwareAccelerated && length >= Vector<byte>.Count * 2)
        {
            var vecSize = Vector<byte>.Count;
            var vThresh = new Vector<byte>((byte)threshold);
            var vOne = Vector<byte>.One;
            var acc = Vector<byte>.Zero;
            var batches = 0;

            var beforeVecs = MemoryMarshal.Cast<byte, Vector<byte>>(before);
            var afterVecs = MemoryMarshal.Cast<byte, Vector<byte>>(after);
            for (var v = 0; v < beforeVecs.Length; v++)
            {
                var va = beforeVecs[v];
                var vb = afterVecs[v];
                var diff = Vector.Subtract(Vector.Max(va, vb), Vector.Min(va, vb));
                var mask = Vector.GreaterThan(diff, vThresh);
                acc = Vector.Add(acc, Vector.BitwiseAnd(mask, vOne));
                if (++batches == byte.MaxValue)
                {
                    changed += SumVectorBytes(acc);
                    acc = Vector<byte>.Zero;
                    batches = 0;
                }
            }

            if (batches > 0)
            {
                changed += SumVectorBytes(acc);
            }
            i = beforeVecs.Length * vecSize;
        }

        for (; i < length; i++)
        {
            var diff = before[i] - after[i];
            if (diff > threshold || diff < -threshold)
            {
                changed++;
            }
        }
        return (double)changed / length;
    }

    private static long SumVectorBytes(Vector<byte> vector)
    {
        long sum = 0;
        for (var i = 0; i < Vector<byte>.Count; i++)
        {
            sum += vector[i];
        }
        return sum;
    }

    public static async Task<VerifyResult> ClosedLoopVerifyAsync(
        byte[]? beforeFrame,
        Func<CancellationToken, Task<byte[]?>> readFrame,
        Func<byte[], bool>? predicate = null,
        TimeSpan? timeout = null,
        TimeSpan? interval = null,
        double minChangeRatio = 0.01,
        FrameWatcher? watcher = null,
        Func<double>? clock = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readFrame);
        var maxWait = timeout ?? TimeSpan.FromSeconds(2);
        var pollStep = interval ?? TimeSpan.FromMilliseconds(100);
        if (maxWait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "timeout must be non-negative.");
        }
        if (pollStep < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "interval must be non-negative.");
        }
        if (minChangeRatio is < 0.0 or > 1.0 || double.IsNaN(minChangeRatio))
        {
            throw new ArgumentOutOfRangeException(nameof(minChangeRatio), "minChangeRatio must be between 0.0 and 1.0.");
        }

        var nowFn = clock ?? MonotonicSeconds;
        var start = nowFn();
        var deadline = start + maxWait.TotalSeconds;
        var lastRatio = 0.0;
        byte[]? lastFrame = null;
        CancellationTokenSource? linkedCts = null;
        CancellationToken cachedWatchToken = default;

        try
        {
            while (true)
            {
                if (TryGetInterrupt(watcher, out var interruptKind, out var interruptReason))
                {
                    return new VerifyResult(
                        Verified: false,
                        Elapsed: Math.Max(0.0, nowFn() - start),
                        ChangeRatio: lastRatio,
                        InterruptReason: interruptReason,
                        InterruptKind: interruptKind,
                        Frame: lastFrame);
                }

                cancellationToken.ThrowIfCancellationRequested();

                CancellationToken pollToken;
                if (watcher is null)
                {
                    pollToken = cancellationToken;
                }
                else
                {
                    var watchToken = watcher.InterruptToken;
                    if (!cancellationToken.CanBeCanceled)
                    {
                        pollToken = watchToken;
                    }
                    else
                    {
                        if (linkedCts is null || watchToken != cachedWatchToken)
                        {
                            linkedCts?.Dispose();
                            cachedWatchToken = watchToken;
                            try
                            {
                                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, watchToken);
                            }
                            catch (ObjectDisposedException)
                            {
                                // Concurrent ClearInterrupt() or Dispose() replaced the watcher CTS; re-check loop state.
                                linkedCts = null;
                                continue;
                            }
                        }
                        pollToken = linkedCts.Token;
                    }
                }

                byte[]? frame = null;
                try
                {
                    frame = await readFrame(pollToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Watcher interrupt fired (possibly cleared concurrently); handled below.
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    frame = null;
                }

                if (TryGetInterrupt(watcher, out interruptKind, out interruptReason))
                {
                    return new VerifyResult(
                        Verified: false,
                        Elapsed: Math.Max(0.0, nowFn() - start),
                        ChangeRatio: lastRatio,
                        InterruptReason: interruptReason,
                        InterruptKind: interruptKind,
                        Frame: frame ?? lastFrame);
                }

                if (frame is not null)
                {
                    lastFrame = frame;
                    lastRatio = beforeFrame is null
                        ? 0.0
                        : ComputeFrameChangeRatio(beforeFrame, frame);

                    if (predicate is not null)
                    {
                        if (predicate(frame))
                        {
                            return new VerifyResult(
                                Verified: true,
                                Elapsed: Math.Max(0.0, nowFn() - start),
                                ChangeRatio: lastRatio,
                                Frame: frame);
                        }
                    }
                    else if (lastRatio >= minChangeRatio)
                    {
                        return new VerifyResult(
                            Verified: true,
                            Elapsed: Math.Max(0.0, nowFn() - start),
                            ChangeRatio: lastRatio,
                            Frame: frame);
                    }
                }

                var now = nowFn();
                if (now >= deadline)
                {
                    return new VerifyResult(
                        Verified: false,
                        Elapsed: Math.Max(0.0, now - start),
                        ChangeRatio: lastRatio,
                        Frame: lastFrame);
                }

                var remaining = TimeSpan.FromSeconds(Math.Max(0.0, deadline - now));
                var step = pollStep < remaining ? pollStep : remaining;
                if (step > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(step, pollToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (TryGetInterrupt(watcher, out interruptKind, out interruptReason))
                        {
                            return new VerifyResult(
                                Verified: false,
                                Elapsed: Math.Max(0.0, nowFn() - start),
                                ChangeRatio: lastRatio,
                                InterruptReason: interruptReason,
                                InterruptKind: interruptKind,
                                Frame: lastFrame);
                        }
                    }
                }
            }
        }
        finally
        {
            linkedCts?.Dispose();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? runCts;
        Task? loopTask;
        CancellationTokenSource interruptCts;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            runCts = _runCts;
            loopTask = _loopTask;
            _runCts = null;
            _loopTask = null;
            interruptCts = _interruptCts;
        }

        if (runCts is not null)
        {
            try
            {
                runCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            if (loopTask is null || loopTask.IsCompleted)
            {
                runCts.Dispose();
            }
            else
            {
                _ = loopTask.ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    runCts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        interruptCts.Dispose();
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Keep watcher resilient against unexpected probe failures.
            }

            try
            {
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private InterruptEvent? HandleFrameFailure(string reason, string package, long expectedGen)
    {
        int errors;
        lock (_lock)
        {
            if (_generation != expectedGen)
            {
                return null;
            }
            _frameErrors++;
            errors = _frameErrors;
            Volatile.Write(ref _frameErrors, errors);
        }

        if (errors < MaxFrameErrors)
        {
            return null;
        }

        var ev = new InterruptEvent(
            Kind: InterruptStreamLost,
            Reason: $"{reason} ({errors} consecutive failures)",
            Package: package,
            Timestamp: _clock());
        return Emit(ev, expectedGen) ? ev : null;
    }

    private bool Emit(InterruptEvent ev, long expectedGen)
    {
        Action<InterruptEvent>[] callbacks;
        CancellationTokenSource ctsToCancel;
        TaskCompletionSource<InterruptEvent> tcsToSignal;
        lock (_lock)
        {
            if (_disposed || _generation != expectedGen)
            {
                return false;
            }
            if (_latest is not null
                && string.Equals(_latest.Kind, ev.Kind, StringComparison.Ordinal)
                && string.Equals(_latest.Package, ev.Package, StringComparison.Ordinal)
                && string.Equals(_latest.Reason, ev.Reason, StringComparison.Ordinal))
            {
                return false;
            }
            _latest = ev;
            ctsToCancel = _interruptCts;
            tcsToSignal = _interruptTcs;
            callbacks = _subscriberSnapshot;
        }

        try
        {
            ctsToCancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        tcsToSignal.TrySetResult(ev);

        foreach (var callback in callbacks)
        {
            try
            {
                callback(ev);
            }
            catch
            {
                // Subscriber faults must not disrupt perception loop.
            }
        }
        return true;
    }

    private static bool TryGetInterrupt(FrameWatcher? watcher, out string? kind, out string? reason)
    {
        kind = null;
        reason = null;
        if (watcher is null || !watcher.ShouldAbort)
        {
            return false;
        }
        var ev = watcher.LatestInterrupt;
        if (ev is null)
        {
            kind = "manual";
            reason = "watcher interrupted";
        }
        else
        {
            kind = ev.Kind;
            reason = ev.Reason;
        }
        return true;
    }

    private static string ForegroundReason(string front, string expected) =>
        string.Equals(front, PlayStorePackage, StringComparison.Ordinal)
            ? $"Google Play ({PlayStorePackage}) is in front instead of {expected}; not continuing"
            : $"{front} is in front instead of {expected} (it crashed or closed); not continuing";

    private static double MonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private sealed class Subscription(FrameWatcher owner, Action<InterruptEvent> callback) : IDisposable
    {
        private Action<InterruptEvent>? _callback = callback;

        public void Dispose()
        {
            var cb = Interlocked.Exchange(ref _callback, null);
            if (cb is not null)
            {
                owner.Unsubscribe(cb);
            }
        }
    }
}
