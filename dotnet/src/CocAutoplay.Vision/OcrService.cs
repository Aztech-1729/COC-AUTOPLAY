#if WINDOWS10_0_19041_OR_GREATER
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
#endif

namespace CocAutoplay.Vision;

/// <summary>
/// Result returned by an <see cref="IOcrEngine"/> implementation.
/// </summary>
public sealed record OcrResult(
    string Text,
    bool Success,
    string EngineName,
    string? ErrorMessage = null);

/// <summary>
/// Abstraction for local in-process OCR without spawning external shells or subprocesses.
/// </summary>
public interface IOcrEngine
{
    string EngineName { get; }
    bool IsAvailable { get; }
    Task<OcrResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken = default);
}

/// <summary>
/// In-process Windows.Media.Ocr adapter (zero PowerShell subprocess).
/// </summary>
/// <remarks>
/// To enable real WinRT OCR, switch <c>CocAutoplay.Vision.csproj</c> (and referencing Windows hosts/tests)
/// from <c>&lt;TargetFramework&gt;net10.0&lt;/TargetFramework&gt;</c> to
/// <c>&lt;TargetFramework&gt;net10.0-windows10.0.19041.0&lt;/TargetFramework&gt;</c> on a machine with
/// <c>Microsoft.Windows.SDK.NET.Ref</c> installed. On plain <c>net10.0</c>, this adapter acts as a clean
/// non-throwing stub reporting <see cref="IsAvailable"/> = <c>false</c>.
/// </remarks>
public sealed class WinRtOcrAdapter : IOcrEngine
{
#if WINDOWS10_0_19041_OR_GREATER
    public string EngineName => "Windows.Media.Ocr";
    public bool IsAvailable { get; } = OcrEngine.TryCreateFromUserProfileLanguages() is not null;

    public async Task<OcrResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (imageBytes.IsEmpty)
        {
            return new OcrResult(string.Empty, false, EngineName, "Image buffer is empty.");
        }

        OcrEngine? engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            return new OcrResult(string.Empty, false, EngineName, "No WinRT OCR language pack is available for the current user profile.");
        }

        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(imageBytes.ToArray().AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
        stream.Seek(0);

        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
        using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync().AsTask(cancellationToken).ConfigureAwait(false);
        Windows.Media.Ocr.OcrResult result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);

        return new OcrResult(result.Text ?? string.Empty, true, EngineName);
    }
#else
    private const string StubMessage =
        "WinRT OCR is disabled on TFM 'net10.0'. Switch <TargetFramework> in CocAutoplay.Vision.csproj " +
        "to 'net10.0-windows10.0.19041.0' (requires Microsoft.Windows.SDK.NET.Ref) to call Windows.Media.Ocr " +
        "directly without any PowerShell subprocess.";

    public string EngineName => "Windows.Media.Ocr (stub on net10.0)";
    public bool IsAvailable => false;

    public Task<OcrResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string message = imageBytes.IsEmpty
            ? "Image buffer is empty."
            : StubMessage;

        return Task.FromResult(new OcrResult(string.Empty, false, EngineName, message));
    }
#endif
}
