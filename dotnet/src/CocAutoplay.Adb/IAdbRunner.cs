using System.Text;

namespace CocAutoplay.Adb;

/// <summary>
/// Captures the result of invoking an external ADB or emulator CLI command.
/// </summary>
public sealed record AdbCommandResult(int ExitCode, byte[] StdOut, string StdErr)
{
    public bool IsSuccess => ExitCode == 0;

    /// <summary>
    /// Decodes standard output as UTF-8 (replacing invalid byte sequences).
    /// </summary>
    public string StdOutText => Encoding.UTF8.GetString(StdOut);
}

/// <summary>
/// Represents a failure executing or parsing an ADB or emulator command.
/// </summary>
public sealed class AdbException : Exception
{
    public AdbException(string message) : base(message)
    {
    }

    public AdbException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Abstraction over process execution so ADB and emulator managers can be unit-tested without real binaries.
/// </summary>
public interface IAdbRunner
{
    Task<AdbCommandResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}
