using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace CocAutoplay.App.Services;

public sealed record LiveConsoleEntry(
    DateTimeOffset Timestamp,
    int FarmNumber,
    string AccountName,
    string Level,
    string Text);

/// <summary>
/// Manages explicit user-started Python <c>farmbot</c> worker processes per account,
/// streaming stdout/stderr live into an in-memory ring buffer and tracking live
/// phase status (LOADING / SCOUTING / ATTACKING / UPGRADING / ERROR / IDLE).
/// Never launches processes automatically on startup, smoke tests, or screenshot renders.
/// </summary>
public sealed class BotWorkerManager : IDisposable
{
    private const int MaxLogLines = 400;

    private sealed class WorkerSlot(Process process)
    {
        public Process Process { get; } = process;
        private int _stopRequested;
        private int _disposed;

        public bool IsStopRequested => Volatile.Read(ref _stopRequested) != 0;
        public bool MarkStopRequested() => Interlocked.Exchange(ref _stopRequested, 1) == 0;

        public void DisposeOnce()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Process.Dispose();
        }
    }

    private readonly Dictionary<int, WorkerSlot> _workers = new();
    private readonly Lock _workersLock = new();
    private readonly ConcurrentDictionary<int, string> _phaseByFarm = new();
    private readonly Queue<LiveConsoleEntry> _consoleRing = new();
    private readonly Lock _logLock = new();
    private bool _disposed;

    public event Action<LiveConsoleEntry>? LogLineReceived;
    public event Action<int, string>? FarmPhaseChanged;

    public bool IsFarmWorkerRunning(int farmNumber)
    {
        lock (_workersLock)
        {
            return _workers.TryGetValue(farmNumber, out var slot) && SafeIsRunning(slot.Process);
        }
    }

    public string GetFarmPhase(int farmNumber) =>
        _phaseByFarm.TryGetValue(farmNumber, out var phase) ? phase : "IDLE";

    public int RunningWorkerCount
    {
        get
        {
            lock (_workersLock)
            {
                return _workers.Values.Count(static s => SafeIsRunning(s.Process));
            }
        }
    }

    public IReadOnlyList<LiveConsoleEntry> GetRecentLogs()
    {
        lock (_logLock)
        {
            return _consoleRing.ToList();
        }
    }

    public void ClearLogs()
    {
        lock (_logLock)
        {
            _consoleRing.Clear();
        }
    }

    public bool StartFarmBot(string workspaceRoot, string pythonExe, int farmNumber, string accountName, int? maxAttacks = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(pythonExe))
            return false;
        if (IsFarmWorkerRunning(farmNumber))
            return false;

        var startInfo = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = workspaceRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-u");
        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add("farmbot");
        startInfo.ArgumentList.Add("run");
        if (farmNumber > 1)
        {
            startInfo.ArgumentList.Add("--farm");
            startInfo.ArgumentList.Add(farmNumber.ToString(CultureInfo.InvariantCulture));
        }
        if (maxAttacks is > 0)
        {
            startInfo.ArgumentList.Add("--max-attacks");
            startInfo.ArgumentList.Add(maxAttacks.Value.ToString(CultureInfo.InvariantCulture));
        }

        return LaunchWorker(startInfo, farmNumber, accountName,
            maxAttacks is > 0 ? $"Started {accountName} ({maxAttacks} attack)" : $"Started {accountName} continuous loop");
    }

    public bool StopFarmBot(int farmNumber, string accountName)
    {
        WorkerSlot? slot;
        lock (_workersLock)
        {
            if (!_workers.TryGetValue(farmNumber, out slot))
                return false;
            _workers.Remove(farmNumber);
        }

        slot.MarkStopRequested();
        try
        {
            if (!slot.Process.HasExited)
                slot.Process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process already exited.
        }
        finally
        {
            slot.DisposeOnce();
        }

        SetPhase(farmNumber, "STOPPED");
        EmitLog(farmNumber, accountName, "INFO", $"Stopped {accountName} bot worker.");
        return true;
    }

    public void StopAll()
    {
        List<int> farmNumbers;
        lock (_workersLock)
        {
            farmNumbers = [.. _workers.Keys];
        }

        foreach (var farmNum in farmNumbers)
            StopFarmBot(farmNum, $"Farm {farmNum.ToString(CultureInfo.InvariantCulture)}");
    }

    private bool LaunchWorker(ProcessStartInfo startInfo, int farmNumber, string accountName, string startMsg)
    {
        var proc = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        var slot = new WorkerSlot(proc);

        lock (_workersLock)
        {
            if (_disposed)
            {
                slot.DisposeOnce();
                return false;
            }
            if (_workers.TryGetValue(farmNumber, out var existing))
            {
                if (SafeIsRunning(existing.Process))
                {
                    slot.DisposeOnce();
                    return false;
                }
                _workers.Remove(farmNumber);
                existing.DisposeOnce();
            }
            _workers[farmNumber] = slot;
        }

        try
        {
            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    HandleLine(farmNumber, accountName, e.Data, isErrorStream: false);
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    HandleLine(farmNumber, accountName, e.Data, isErrorStream: true);
            };
            proc.Exited += (_, _) =>
            {
                var wasCurrent = false;
                lock (_workersLock)
                {
                    if (_workers.TryGetValue(farmNumber, out var current) && ReferenceEquals(current, slot))
                    {
                        _workers.Remove(farmNumber);
                        wasCurrent = true;
                    }
                }

                var code = 0;
                if (!slot.IsStopRequested)
                {
                    try { code = proc.ExitCode; } catch { }
                    if (wasCurrent)
                    {
                        SetPhase(farmNumber, code == 0 ? "IDLE" : "ERROR");
                        EmitLog(farmNumber, accountName, code == 0 ? "INFO" : "WARN",
                            $"Worker exited (code {code.ToString(CultureInfo.InvariantCulture)}).");
                    }
                }

                slot.DisposeOnce();
            };

            if (!proc.Start())
            {
                RemoveSlotIfCurrent(farmNumber, slot);
                slot.DisposeOnce();
                return false;
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            SetPhase(farmNumber, "STARTING");
            EmitLog(farmNumber, accountName, "INFO", startMsg);
            return true;
        }
        catch (Exception ex)
        {
            RemoveSlotIfCurrent(farmNumber, slot);
            slot.DisposeOnce();
            SetPhase(farmNumber, "ERROR");
            EmitLog(farmNumber, accountName, "ERROR", $"Launch failed: {ex.Message}");
            return false;
        }
    }

    private void RemoveSlotIfCurrent(int farmNumber, WorkerSlot slot)
    {
        lock (_workersLock)
        {
            if (_workers.TryGetValue(farmNumber, out var current) && ReferenceEquals(current, slot))
                _workers.Remove(farmNumber);
        }
    }

    private void HandleLine(int farmNumber, string accountName, string line, bool isErrorStream)
    {
        var level = ClassifyLevel(line, isErrorStream);
        EmitLog(farmNumber, accountName, level, line);

        var nextPhase = InferPhase(line);
        if (nextPhase is not null)
            SetPhase(farmNumber, nextPhase);
    }

    private static string ClassifyLevel(string line, bool isErrorStream)
    {
        if (line.Contains(" ERROR ", StringComparison.OrdinalIgnoreCase) || line.Contains("Traceback", StringComparison.Ordinal))
            return "ERROR";
        if (line.Contains(" WARNING ", StringComparison.OrdinalIgnoreCase) || line.Contains(" WARN ", StringComparison.OrdinalIgnoreCase))
            return "WARN";
        if (line.Contains("Attack #", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Result:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Battle result", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Gained gold", StringComparison.OrdinalIgnoreCase))
            return "ATTACK";
        if (isErrorStream && !line.Contains(" INFO ", StringComparison.OrdinalIgnoreCase))
            return "WARN";
        return "INFO";
    }

    private static string? InferPhase(string line)
    {
        if (line.Contains("Starting com.supercell", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Starting LDPlayer", StringComparison.OrdinalIgnoreCase))
            return "LOADING";
        if (line.Contains("Tactical AI", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Troop bar:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Waiting for battle result", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Placed ", StringComparison.OrdinalIgnoreCase))
            return "ATTACKING";
        if (line.Contains("Base ", StringComparison.OrdinalIgnoreCase) && line.Contains("gold", StringComparison.OrdinalIgnoreCase))
            return "SCOUTING";
        if (line.Contains("Upgrad", StringComparison.OrdinalIgnoreCase))
            return "UPGRADING";
        if (line.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
            return "ERROR";
        if (line.Contains("Finished after", StringComparison.OrdinalIgnoreCase))
            return "IDLE";
        return null;
    }

    private void SetPhase(int farmNumber, string phase)
    {
        _phaseByFarm[farmNumber] = phase;
        FarmPhaseChanged?.Invoke(farmNumber, phase);
    }

    private void EmitLog(int farmNumber, string accountName, string level, string text)
    {
        var entry = new LiveConsoleEntry(DateTimeOffset.Now, farmNumber, accountName, level, text.Trim());
        lock (_logLock)
        {
            while (_consoleRing.Count >= MaxLogLines)
                _consoleRing.Dequeue();
            _consoleRing.Enqueue(entry);
        }
        LogLineReceived?.Invoke(entry);
    }

    private static bool SafeIsRunning(Process p)
    {
        try { return !p.HasExited; } catch { return false; }
    }

    public void Dispose()
    {
        lock (_workersLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        StopAll();
    }
}
