namespace CocAutoplay.Engine;

/// <summary>
/// Abstraction over an asynchronous screenshot frame provider (for example a fast
/// scrcpy/H.264 stream or the reliable ADB <c>screencap</c> fallback).
/// </summary>
public interface IFrameStream : IDisposable
{
    /// <summary>
    /// Identifies the underlying capture backend (e.g., <c>adb_screencap</c>, <c>scrcpy_h264</c>).
    /// </summary>
    string ProviderName { get; }

    /// <summary>
    /// Captures and returns the latest PNG-encoded frame bytes, or <c>null</c> on transient failure.
    /// </summary>
    Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default);
}
