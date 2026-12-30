using CocAutoplay.Adb;

namespace CocAutoplay.Engine;

/// <summary>
/// Reliable fallback <see cref="IFrameStream"/> backed by <see cref="AdbDevice.ScreencapAsync"/>.
/// Does not own or dispose the supplied <see cref="AdbDevice"/>.
/// </summary>
public sealed class AdbScreencapStream : IFrameStream
{
    private readonly AdbDevice _device;
    private volatile bool _disposed;

    public string ProviderName => "adb_screencap";

    public AdbScreencapStream(AdbDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        _device = device;
    }

    public async Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return await _device.ScreencapAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is AdbException or IOException or TimeoutException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
