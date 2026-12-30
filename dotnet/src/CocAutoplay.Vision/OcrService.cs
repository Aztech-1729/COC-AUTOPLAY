#if WINDOWS10_0_19041_OR_GREATER
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
#endif
using OpenCvSharp;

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

/// <summary>
/// Cross-platform, zero-PowerShell, zero-external-dependency OCR engine powered by
/// <see cref="LootDigitReader.LoadGlyphTemplates"/> and <see cref="LootDigitReader.ReadDigitsFromTemplates(Mat, IReadOnlyList{GlyphTemplate}, double, bool)"/>.
/// </summary>
public sealed class TemplateOcrEngine : IOcrEngine, IDisposable
{
    private readonly object _sync = new();
    private readonly string _fontDirectory;
    private readonly double _minScore;
    private readonly bool _isBinaryMask;
    private readonly List<GlyphTemplate> _templates = [];
    private readonly string? _loadError;
    private bool _disposed;

    public string EngineName => "TemplateGlyphOCR";
    public string FontDirectory => _fontDirectory;

    public bool IsAvailable
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && _templates.Count > 0;
            }
        }
    }

    public int TemplateCount
    {
        get
        {
            lock (_sync)
            {
                return _disposed ? 0 : _templates.Count;
            }
        }
    }

    public TemplateOcrEngine(
        string? fontDirectory,
        double minScore = LootDigitReader.DefaultMinGlyphScore,
        bool isBinaryMask = false)
    {
        _minScore = minScore;
        _isBinaryMask = isBinaryMask;

        if (string.IsNullOrWhiteSpace(fontDirectory))
        {
            _fontDirectory = string.Empty;
            _loadError = "Font directory path is empty.";
            return;
        }

        string fullDir;
        try
        {
            fullDir = Path.GetFullPath(fontDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _fontDirectory = string.Empty;
            _loadError = $"Invalid font directory path: {ex.Message}";
            return;
        }

        _fontDirectory = fullDir;
        if (!Directory.Exists(fullDir))
        {
            _loadError = $"Font directory not found: {fullDir}";
            return;
        }

        try
        {
            IReadOnlyList<GlyphTemplate> loaded = LootDigitReader.LoadGlyphTemplates(fullDir);
            _templates.AddRange(loaded);
            if (_templates.Count == 0)
            {
                _loadError = $"No glyph templates found in: {fullDir}";
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException or OpenCvSharpException)
        {
            DisposeTemplatesLocked();
            _loadError = $"Failed to load glyph templates from '{fullDir}': {ex.Message}";
        }
    }

    public Task<OcrResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        if (imageBytes.IsEmpty)
        {
            return Task.FromResult(new OcrResult(string.Empty, false, EngineName, "Image buffer is empty."));
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_templates.Count == 0)
            {
                return Task.FromResult(new OcrResult(string.Empty, false, EngineName, _loadError ?? "No glyph templates are loaded."));
            }
        }

        Mat? decoded = null;
        try
        {
            decoded = Cv2.ImDecode(imageBytes.ToArray(), ImreadModes.Unchanged);
            if (decoded is null || decoded.Empty())
            {
                return Task.FromResult(new OcrResult(string.Empty, false, EngineName, "Failed to decode image bytes."));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Recognize(decoded));
        }
        catch (OpenCvSharpException ex)
        {
            return Task.FromResult(new OcrResult(string.Empty, false, EngineName, $"Failed to decode image bytes: {ex.Message}"));
        }
        finally
        {
            decoded?.Dispose();
        }
    }

    public OcrResult Recognize(Mat image, double? minScore = null, bool? isBinaryMask = null)
    {
        ArgumentNullException.ThrowIfNull(image);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (image.Empty())
            {
                return new OcrResult(string.Empty, false, EngineName, "Image frame is empty.");
            }

            if (_templates.Count == 0)
            {
                return new OcrResult(string.Empty, false, EngineName, _loadError ?? "No glyph templates are loaded.");
            }

            try
            {
                string text = LootDigitReader.ReadDigitsFromTemplates(
                    image,
                    _templates,
                    minScore ?? _minScore,
                    isBinaryMask ?? _isBinaryMask);
                return new OcrResult(text, true, EngineName);
            }
            catch (Exception ex) when (ex is OpenCvSharpException or ArgumentException)
            {
                return new OcrResult(string.Empty, false, EngineName, $"Template OCR failed: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeTemplatesLocked();
        }
    }

    private void DisposeTemplatesLocked()
    {
        for (int i = 0; i < _templates.Count; i++)
        {
            _templates[i].Dispose();
        }

        _templates.Clear();
    }
}
