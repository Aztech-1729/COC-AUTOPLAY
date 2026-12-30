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

    private readonly ConcurrentDictionary<int, Process> _workers = new();
    private readonly ConcurrentDictionary<int, string> _phaseByFarm = new();
    private readonly Queue<LiveConsoleEntry> _consoleRing = new();
    private readonly Lock _logLock = new();
    private bool _disposed;

    public event Action<LiveConsoleEntry>? LogLineReceived;
    public event Action<int, string>? FarmPhaseChanged;

    public bool IsFarmWorkerRunning(int farmNumber) =>
        _workers.TryGetValue(farmNumber, out var p) && SafeIsRunning(p);

    public string GetFarmPhase(int farmNumber) =>
        _phaseByFarm.TryGetValue(farmNumber, out var phase) ? phase : "IDLE";

    public int RunningWorkerCount => _workers.Values.Count(SafeIsRunning);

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
        if (!_workers.TryRemove(farmNumber, out var proc))
            return false;

        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process already exited.
        }
        finally
        {
            proc.Dispose();
        }

        SetPhase(farmNumber, "STOPPED");
        EmitLog(farmNumber, accountName, "INFO", $"Stopped {accountName} bot worker.");
        return true;
    }

    public void StopAll()
    {
        foreach (var farmNum in _workers.Keys.ToList())
            StopFarmBot(farmNum, $"Farm {farmNum}");
    }

    private bool LaunchWorker(ProcessStartInfo startInfo, int farmNumber, string accountName, string startMsg)
    {
        try
        {
            var proc = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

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
                _workers.TryRemove(farmNumber, out _);
                var code = 0;
                try { code = proc.ExitCode; } catch { }
                SetPhase(farmNumber, code == 0 ? "IDLE" : "ERROR");
                EmitLog(farmNumber, accountName, code == 0 ? "INFO" : "WARN",
                    $"Worker exited (code {code}).");
                proc.Dispose();
            };

            if (!proc.Start())
            {
                proc.Dispose();
                return false;
            }

            _workers[farmNumber] = proc;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            SetPhase(farmNumber, "STARTING");
            EmitLog(farmNumber, accountName, "INFO", startMsg);
            return true;
        }
        catch (Exception ex)
        {
            SetPhase(farmNumber, "ERROR");
            EmitLog(farmNumber, accountName, "ERROR", $"Launch failed: {ex.Message}");
            return false;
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
        if (_disposed)
            return;
        _disposed = true;
        StopAll();
    }
}
