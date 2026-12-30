using System.Diagnostics;
using System.Text;

namespace CocAutoplay.Adb;

/// <summary>
/// Executes ADB and emulator CLI binaries directly without a shell or console window.
/// </summary>
public sealed class ProcessAdbRunner : IAdbRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public async Task<AdbCommandResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);

        var effectiveTimeout = timeout ?? DefaultTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var arg in arguments)
        {
            ArgumentNullException.ThrowIfNull(arg, nameof(arguments));
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process '{executable}'.");
        }

        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        using var stdoutBuffer = new MemoryStream();
        var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdoutBuffer, linkedCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
        var exitTask = process.WaitForExitAsync(linkedCts.Token);

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask, exitTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            TryKillTree(process);
            await ObserveTasksAsync(stdoutTask, stderrTask, exitTask).ConfigureAwait(false);
            throw new TimeoutException($"Command '{executable}' timed out after {effectiveTimeout}.");
        }
        catch (OperationCanceledException)
        {
            TryKillTree(process);
            await ObserveTasksAsync(stdoutTask, stderrTask, exitTask).ConfigureAwait(false);
            throw;
        }

        return new AdbCommandResult(process.ExitCode, stdoutBuffer.ToArray(), stderrTask.Result);
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            // Process may have exited between the HasExited check and Kill.
        }
    }

    private static async Task ObserveTasksAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Tasks are expected to fault/cancel after killing the process tree.
        }
    }
}
