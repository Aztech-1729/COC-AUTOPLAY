using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace CocAutoplay.App.Services;

/// <summary>
/// Read-only Win32 window snapshot used for deterministic LDPlayer HWND matching.
/// </summary>
public sealed record WindowCandidateInfo(
    long Hwnd,
    int Pid,
    string ClassName,
    string Title,
    int Width,
    int Height,
    bool IsVisible,
    bool IsIconic);

/// <summary>
/// One native <c>PrintWindow</c> capture attempt (direct window or root-window cropped to a child client rect).
/// </summary>
public readonly record struct CaptureCandidate(
    long Hwnd,
    uint Flags,
    bool IsRootCrop = false,
    int CropX = 0,
    int CropY = 0,
    int OutputWidth = 0,
    int OutputHeight = 0);

/// <summary>
/// Ultra-fast, zero-ADB, zero-PNG Windows HWND live frame mirror using
/// <c>PrintWindow(PW_RENDERFULLCONTENT)</c> straight into ping-pong
/// <see cref="WriteableBitmap"/> buffers (~70 FPS on 860×672 LDPlayer RenderWindow,
/// even when occluded behind our Command Center), with blank-frame rejection,
/// child/root-crop fallback, and transient-failure recovery. Zero unsafe code.
/// </summary>
public sealed class NativeWindowCapture : IDisposable
{
    public const uint PwClientOnly = 1;
    public const uint PwRenderFullContent = 2;
    public const uint PwClientAndFullContent = PwClientOnly | PwRenderFullContent;

    private const uint DibRgbColors = 0;
    private const uint GaRoot = 2;
    private const int MinCaptureDimension = 64;
    private const int MaxCaptureDimension = 4096;

    private readonly Lock _sync = new();
    private IntPtr _dcHwnd;
    private IntPtr _windowDc;
    private IntPtr _memDc;
    private IntPtr _hBitmap;
    private IntPtr _oldObj;
    private int _captureWidth;
    private int _captureHeight;
    private int _outputWidth;
    private int _outputHeight;
    private byte[] _pixelBuffer = [];
    private BitmapInfo _bmi;

    private WriteableBitmap? _front;
    private WriteableBitmap? _back;
    private bool _flip;
    private bool _disposed;

    private long _activeSourceHwnd;
    private CaptureCandidate? _activeCandidate;

    public int ConsecutiveFailures { get; private set; }
    public CaptureCandidate? LastSuccessfulCandidate => _activeCandidate;

    public bool CaptureIntoNextFrame(long hwndValue, out WriteableBitmap? frame, out int width, out int height)
    {
        frame = null;
        width = 0;
        height = 0;

        if (_disposed || !OperatingSystem.IsWindows() || hwndValue == 0)
            return false;

        lock (_sync)
        {
            if (_disposed)
                return false;

            var sourceHwnd = new IntPtr(hwndValue);
            if (!IsWindow(sourceHwnd))
            {
                InvalidateActiveStrategy();
                ReleaseNative();
                _pixelBuffer = [];
                ConsecutiveFailures++;
                return false;
            }

            var rootHwnd = GetAncestor(sourceHwnd, GaRoot);
            if (rootHwnd == IntPtr.Zero)
                rootHwnd = sourceHwnd;

            if (IsIconic(rootHwnd))
            {
                InvalidateActiveStrategy();
                ReleaseNative();
                ConsecutiveFailures++;
                return false;
            }

            CaptureCandidate? failedCached = null;

            // Fast path: reuse the previously winning candidate with zero child enumeration at 60 FPS.
            if (_activeSourceHwnd == hwndValue && _activeCandidate is { } cached)
            {
                if (IsCandidateStillValid(cached) && TryCaptureCandidate(cached, out frame, out width, out height))
                {
                    ConsecutiveFailures = 0;
                    return true;
                }

                failedCached = cached;
                InvalidateActiveStrategy();
            }

            var candidates = BuildCandidatesForLiveHwnd(sourceHwnd, rootHwnd);
            if (failedCached is { } skip)
                candidates = candidates.Where(c => c != skip).ToList();

            WriteableBitmap? capturedFrame = null;
            var capturedWidth = 0;
            var capturedHeight = 0;
            if (TryExecuteCapturePlan(
                    hwndValue,
                    candidates,
                    ref _activeSourceHwnd,
                    ref _activeCandidate,
                    candidate => TryCaptureCandidate(candidate, out capturedFrame, out capturedWidth, out capturedHeight),
                    out _) &&
                capturedFrame is not null &&
                capturedWidth > 0 &&
                capturedHeight > 0)
            {
                frame = capturedFrame;
                width = capturedWidth;
                height = capturedHeight;
                ConsecutiveFailures = 0;
                return true;
            }

            InvalidateActiveStrategy();
            ReleaseNative();
            ConsecutiveFailures++;
            return false;
        }
    }

    /// <summary>
    /// Executes the prioritized candidate list while keeping a fast cached path
    /// and immediately falling back/recovering on transient failures.
    /// </summary>
    public static bool TryExecuteCapturePlan(
        long sourceHwnd,
        IReadOnlyList<CaptureCandidate> candidates,
        ref long cachedSourceHwnd,
        ref CaptureCandidate? cachedCandidate,
        Func<CaptureCandidate, bool> attemptCapture,
        out CaptureCandidate winner)
    {
        winner = default;
        if (sourceHwnd == 0 || candidates.Count == 0)
        {
            cachedSourceHwnd = 0;
            cachedCandidate = null;
            return false;
        }

        CaptureCandidate? failedCached = null;
        if (cachedSourceHwnd == sourceHwnd && cachedCandidate is { } cached && ContainsCandidate(candidates, cached))
        {
            if (attemptCapture(cached))
            {
                winner = cached;
                return true;
            }

            failedCached = cached;
            cachedCandidate = null;
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (failedCached is { } skip && candidate == skip)
                continue;

            if (attemptCapture(candidate))
            {
                cachedSourceHwnd = sourceHwnd;
                cachedCandidate = candidate;
                winner = candidate;
                return true;
            }
        }

        cachedSourceHwnd = 0;
        cachedCandidate = null;
        return false;
    }

    /// <summary>
    /// Builds an ordered list of <c>PrintWindow</c> attempts covering direct render child capture,
    /// flag fallbacks (<c>2 → 3 → 1 → 0</c>), and <c>GA_ROOT</c> ancestor cropping for GPU child surfaces.
    /// </summary>
    public static IReadOnlyList<CaptureCandidate> BuildCandidateList(
        long hwnd,
        int clientWidth,
        int clientHeight,
        long preferredChildHwnd = 0,
        int childWidth = 0,
        int childHeight = 0,
        long rootHwnd = 0,
        int rootWidth = 0,
        int rootHeight = 0,
        int cropX = 0,
        int cropY = 0)
    {
        var list = new List<CaptureCandidate>(10);
        uint[] flagOrder = [PwRenderFullContent, PwClientAndFullContent, PwClientOnly, 0];

        var hasValidChild = preferredChildHwnd != 0 &&
                            preferredChildHwnd != hwnd &&
                            IsValidDimension(childWidth, childHeight);
        var hasValidSelf = hwnd != 0 && IsValidDimension(clientWidth, clientHeight);

        if (hasValidChild)
        {
            foreach (var flags in flagOrder)
                AddUnique(list, new CaptureCandidate(preferredChildHwnd, flags, false, 0, 0, childWidth, childHeight));

            // If caller passed parent/main frame and child PrintWindow fails on GPU surface, crop parent!
            if (rootHwnd != 0 && IsValidCrop(rootWidth, rootHeight, cropX, cropY, childWidth, childHeight))
            {
                AddUnique(list, new CaptureCandidate(rootHwnd, PwRenderFullContent, true, cropX, cropY, childWidth, childHeight));
                AddUnique(list, new CaptureCandidate(rootHwnd, 0, true, cropX, cropY, childWidth, childHeight));
            }
            else if (hasValidSelf && IsValidCrop(clientWidth, clientHeight, cropX, cropY, childWidth, childHeight))
            {
                AddUnique(list, new CaptureCandidate(hwnd, PwRenderFullContent, true, cropX, cropY, childWidth, childHeight));
                AddUnique(list, new CaptureCandidate(hwnd, 0, true, cropX, cropY, childWidth, childHeight));
            }
        }

        if (hasValidSelf)
        {
            foreach (var flags in flagOrder)
                AddUnique(list, new CaptureCandidate(hwnd, flags, false, 0, 0, clientWidth, clientHeight));

            if (!hasValidChild && rootHwnd != 0 && rootHwnd != hwnd &&
                IsValidCrop(rootWidth, rootHeight, cropX, cropY, clientWidth, clientHeight))
            {
                AddUnique(list, new CaptureCandidate(rootHwnd, PwRenderFullContent, true, cropX, cropY, clientWidth, clientHeight));
                AddUnique(list, new CaptureCandidate(rootHwnd, 0, true, cropX, cropY, clientWidth, clientHeight));
            }
        }

        // Last resort when a tiny/wrapper HWND was supplied and we have a valid root frame.
        if (!hasValidChild && !hasValidSelf && rootHwnd != 0 && IsValidDimension(rootWidth, rootHeight))
        {
            AddUnique(list, new CaptureCandidate(rootHwnd, PwRenderFullContent, false, 0, 0, rootWidth, rootHeight));
            AddUnique(list, new CaptureCandidate(rootHwnd, 0, false, 0, 0, rootWidth, rootHeight));
        }

        return list;
    }

    /// <summary>
    /// Detects blank/all-black BGRA frames (both <c>0x00000000</c> and opaque <c>0xFF000000</c>)
    /// while remaining nanosecond-fast on live frames.
    /// </summary>
    public static bool IsRegionBlankBgra(
        ReadOnlySpan<byte> bgra,
        int bufferWidth,
        int cropX,
        int cropY,
        int cropWidth,
        int cropHeight)
    {
        if (bufferWidth <= 0 || cropWidth <= 0 || cropHeight <= 0 || cropX < 0 || cropY < 0)
            return true;
        if (cropX + cropWidth > bufferWidth)
            return true;

        var strideLong = (long)bufferWidth * 4;
        if (strideLong <= 0 || strideLong > int.MaxValue || bgra.Length < strideLong)
            return true;

        var stride = (int)strideLong;
        var bufferHeight = bgra.Length / stride;
        if (cropY + cropHeight > bufferHeight)
            return true;

        var endX = cropX + cropWidth;
        var endY = cropY + cropHeight;
        var stepX = Math.Max(1, cropWidth / 32);
        var stepY = Math.Max(1, cropHeight / 32);

        // Coarse sample rejects live frames on the very first non-black pixel.
        for (var y = cropY; y < endY; y += stepY)
        {
            var rowOffset = y * stride;
            for (var x = cropX; x < endX; x += stepX)
            {
                var idx = rowOffset + (x * 4);
                if ((bgra[idx] | bgra[idx + 1] | bgra[idx + 2]) != 0)
                    return false;
            }
        }

        // Confirm full region so a small non-black element is never misclassified as blank.
        for (var y = cropY; y < endY; y++)
        {
            var rowOffset = y * stride;
            for (var x = cropX; x < endX; x++)
            {
                var idx = rowOffset + (x * 4);
                if ((bgra[idx] | bgra[idx + 1] | bgra[idx + 2]) != 0)
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Ranks top-level windows to match an LDPlayer instance by PID first, then LDPlayer class + title.
    /// Guards against matching unrelated windows (browsers, terminals, Explorer) with substring titles.
    /// </summary>
    public static WindowCandidateInfo? SelectBestTopWindow(
        IReadOnlyList<WindowCandidateInfo> windows,
        int vmPid,
        int vmBoxPid,
        string? expectedTitle)
    {
        WindowCandidateInfo? best = null;
        var bestScore = int.MinValue;
        var bestArea = -1L;
        var title = expectedTitle?.Trim() ?? string.Empty;

        foreach (var w in windows)
        {
            if (w.Hwnd == 0 || !w.IsVisible || !IsValidDimension(w.Width, w.Height))
                continue;

            var pidMatches = (vmPid > 0 && w.Pid == vmPid) || (vmBoxPid > 0 && w.Pid == vmBoxPid);
            var isLdClass = IsLdPlayerTopClass(w.ClassName);
            var titleMatches = title.Length > 0 && string.Equals(w.Title.Trim(), title, StringComparison.OrdinalIgnoreCase);

            int score;
            if (pidMatches && isLdClass)
                score = 400 + (titleMatches ? 50 : 0);
            else if (pidMatches && titleMatches)
                score = 350;
            else if (pidMatches)
                score = 250;
            else if (titleMatches && (isLdClass || LooksLikeEmulatorClass(w.ClassName)))
                score = 150 + (isLdClass ? 25 : 0);
            else
                continue;

            if (!w.IsIconic)
                score += 20;

            var area = (long)w.Width * w.Height;
            if (score > bestScore || (score == bestScore && area > bestArea))
            {
                best = w;
                bestScore = score;
                bestArea = area;
            }
        }

        return best;
    }

    /// <summary>
    /// Ranks child windows inside an LDPlayer main frame to locate the actual Android render surface.
    /// </summary>
    public static WindowCandidateInfo? SelectBestRenderChild(IReadOnlyList<WindowCandidateInfo> children)
    {
        WindowCandidateInfo? best = null;
        var bestTier = 0;
        var bestArea = -1L;

        foreach (var c in children)
        {
            if (c.Hwnd == 0 || !c.IsVisible || !IsValidDimension(c.Width, c.Height))
                continue;

            var tier = ScoreRenderChildClass(c.ClassName, c.Title);
            var area = (long)c.Width * c.Height;

            if (tier > bestTier || (tier == bestTier && area > bestArea))
            {
                best = c;
                bestTier = tier;
                bestArea = area;
            }
        }

        return best;
    }

    /// <summary>
    /// Resolves valid <c>(TopHwnd, BindHwnd)</c> handles for a running LDPlayer instance.
    /// Recovers gracefully when <c>ldconsole list2</c> returns <c>0</c>, stale handles,
    /// or non-render child windows.
    /// </summary>
    public static (long TopHwnd, long BindHwnd) ResolveEmulatorHandles(
        int vmPid,
        int vmBoxPid,
        string? title,
        long reportedTopHwnd,
        long reportedBindHwnd)
    {
        if (!OperatingSystem.IsWindows())
            return (reportedTopHwnd, reportedBindHwnd);

        try
        {
            var top = ResolveTopHwnd(vmPid, vmBoxPid, title, reportedTopHwnd);
            if (top == IntPtr.Zero)
                return (0, 0);

            var bind = ResolveBindHwnd(top, vmPid, vmBoxPid, reportedBindHwnd);
            return (top.ToInt64(), bind.ToInt64());
        }
        catch
        {
            return (reportedTopHwnd, reportedBindHwnd);
        }
    }

    private static IntPtr ResolveTopHwnd(int vmPid, int vmBoxPid, string? title, long reportedTopHwnd)
    {
        if (reportedTopHwnd != 0)
        {
            var candidate = new IntPtr(reportedTopHwnd);
            if (IsWindow(candidate) && IsWindowVisible(candidate) && TryGetWindowSize(candidate, out var rw, out var rh) && IsValidDimension(rw, rh))
            {
                GetWindowThreadProcessId(candidate, out var pid);
                var pidOk = (vmPid <= 0 && vmBoxPid <= 0) ||
                            (vmPid > 0 && pid == (uint)vmPid) ||
                            (vmBoxPid > 0 && pid == (uint)vmBoxPid);
                if (pidOk)
                    return candidate;
            }
        }

        var topWindows = EnumerateTopWindows();
        var best = SelectBestTopWindow(topWindows, vmPid, vmBoxPid, title);
        return best is not null ? new IntPtr(best.Hwnd) : IntPtr.Zero;
    }

    private static IntPtr ResolveBindHwnd(IntPtr topHwnd, int vmPid, int vmBoxPid, long reportedBindHwnd)
    {
        if (reportedBindHwnd != 0)
        {
            var candidate = new IntPtr(reportedBindHwnd);
            if (IsWindow(candidate) &&
                IsWindowVisible(candidate) &&
                TryGetClientSize(candidate, out var cw, out var ch) &&
                IsValidDimension(cw, ch))
            {
                var root = GetAncestor(candidate, GaRoot);
                GetWindowThreadProcessId(candidate, out var pid);
                var belongsToTop = root == topHwnd ||
                                   (vmPid > 0 && pid == (uint)vmPid) ||
                                   (vmBoxPid > 0 && pid == (uint)vmBoxPid);
                if (belongsToTop)
                    return candidate;
            }
        }

        var children = EnumerateChildWindows(topHwnd);
        var bestChild = SelectBestRenderChild(children);
        return bestChild is not null ? new IntPtr(bestChild.Hwnd) : IntPtr.Zero;
    }

    private IReadOnlyList<CaptureCandidate> BuildCandidatesForLiveHwnd(IntPtr sourceHwnd, IntPtr rootHwnd)
    {
        var hasSelfClient = TryGetClientSize(sourceHwnd, out var selfW, out var selfH);
        var hasRootRect = TryGetWindowRect(rootHwnd, out var rootRect);
        var rootW = hasRootRect ? rootRect.Right - rootRect.Left : 0;
        var rootH = hasRootRect ? rootRect.Bottom - rootRect.Top : 0;

        long childHwnd = 0;
        var childW = 0;
        var childH = 0;
        var cropX = 0;
        var cropY = 0;

        // If caller passed a top-level frame or a tiny wrapper, discover the actual render child.
        var searchingInsideChild = sourceHwnd != rootHwnd && IsValidDimension(selfW, selfH);
        var searchRoot = searchingInsideChild ? sourceHwnd : rootHwnd;
        var children = EnumerateChildWindows(searchRoot);
        var bestChild = SelectBestRenderChild(children);
        if (bestChild is not null &&
            bestChild.Hwnd != sourceHwnd.ToInt64() &&
            (!searchingInsideChild || ScoreRenderChildClass(bestChild.ClassName, bestChild.Title) >= 2))
        {
            childHwnd = bestChild.Hwnd;
            childW = bestChild.Width;
            childH = bestChild.Height;
            if (hasRootRect && TryComputeCropOrigin(new IntPtr(childHwnd), rootRect, out var cx, out var cy))
            {
                cropX = cx;
                cropY = cy;
            }
        }
        else if (hasSelfClient && hasRootRect && sourceHwnd != rootHwnd &&
                 TryComputeCropOrigin(sourceHwnd, rootRect, out var scx, out var scy))
        {
            cropX = scx;
            cropY = scy;
        }

        return BuildCandidateList(
            hwnd: sourceHwnd.ToInt64(),
            clientWidth: hasSelfClient ? selfW : 0,
            clientHeight: hasSelfClient ? selfH : 0,
            preferredChildHwnd: childHwnd,
            childWidth: childW,
            childHeight: childH,
            rootHwnd: rootHwnd.ToInt64(),
            rootWidth: rootW,
            rootHeight: rootH,
            cropX: cropX,
            cropY: cropY);
    }

    private bool IsCandidateStillValid(CaptureCandidate candidate)
    {
        if (candidate.Hwnd == 0 || !IsValidDimension(candidate.OutputWidth, candidate.OutputHeight))
            return false;

        var target = new IntPtr(candidate.Hwnd);
        if (!IsWindow(target) || IsIconic(target))
            return false;

        if (candidate.IsRootCrop)
        {
            return TryGetWindowRect(target, out var rr) &&
                   IsValidCrop(rr.Right - rr.Left, rr.Bottom - rr.Top, candidate.CropX, candidate.CropY, candidate.OutputWidth, candidate.OutputHeight);
        }

        return TryGetClientSize(target, out var cw, out var ch) &&
               cw == candidate.OutputWidth &&
               ch == candidate.OutputHeight;
    }

    private bool TryCaptureCandidate(CaptureCandidate candidate, out WriteableBitmap? frame, out int width, out int height)
    {
        frame = null;
        width = 0;
        height = 0;

        var target = new IntPtr(candidate.Hwnd);
        if (!IsWindow(target))
            return false;

        int capW;
        int capH;
        if (candidate.IsRootCrop)
        {
            if (!TryGetWindowRect(target, out var wr))
                return false;
            capW = wr.Right - wr.Left;
            capH = wr.Bottom - wr.Top;
            if (!IsValidCrop(capW, capH, candidate.CropX, candidate.CropY, candidate.OutputWidth, candidate.OutputHeight))
                return false;
        }
        else
        {
            if (!TryGetClientSize(target, out capW, out capH) || !IsValidDimension(capW, capH))
                return false;
            if (candidate.OutputWidth > 0 && candidate.OutputHeight > 0 &&
                (capW != candidate.OutputWidth || capH != candidate.OutputHeight))
            {
                return false;
            }
        }

        if (!EnsureNativeResources(target, capW, capH))
            return false;

        if (!PrintWindow(target, _memDc, candidate.Flags))
            return false;

        // MSDN requirement: hbmp must not be selected into a DC when GetDIBits runs.
        var restoredOld = false;
        if (_oldObj != IntPtr.Zero)
        {
            SelectObject(_memDc, _oldObj);
            restoredOld = true;
        }

        int copied;
        try
        {
            copied = GetDIBits(_memDc, _hBitmap, 0, (uint)_captureHeight, _pixelBuffer, ref _bmi, DibRgbColors);
        }
        finally
        {
            if (restoredOld)
                SelectObject(_memDc, _hBitmap);
        }

        if (copied <= 0)
            return false;

        var outW = candidate.OutputWidth > 0 ? candidate.OutputWidth : capW;
        var outH = candidate.OutputHeight > 0 ? candidate.OutputHeight : capH;
        var cropX = candidate.IsRootCrop ? candidate.CropX : 0;
        var cropY = candidate.IsRootCrop ? candidate.CropY : 0;

        if (IsRegionBlankBgra(_pixelBuffer, _captureWidth, cropX, cropY, outW, outH))
            return false;

        if (!EnsureOutputBitmaps(outW, outH))
            return false;

        // Ping-pong between two persistent WriteableBitmaps: zero GC alloc, zero tearing!
        var nextFlip = !_flip;
        var bitmapTarget = _flip ? _back : _front;
        if (bitmapTarget is null)
            return false;

        var srcStride = _captureWidth * 4;
        var dstRowBytes = outW * 4;
        var cropOffsetBytes = cropX * 4;
        var maxOffsetNeeded = (((cropY + outH - 1) * srcStride) + cropOffsetBytes) + dstRowBytes;
        if (maxOffsetNeeded > _pixelBuffer.Length)
            return false;

        using (var fb = bitmapTarget.Lock())
        {
            if (!candidate.IsRootCrop && fb.RowBytes == srcStride)
            {
                Marshal.Copy(_pixelBuffer, 0, fb.Address, srcStride * outH);
            }
            else
            {
                for (var y = 0; y < outH; y++)
                {
                    var srcOffset = ((cropY + y) * srcStride) + cropOffsetBytes;
                    Marshal.Copy(_pixelBuffer, srcOffset, fb.Address + (y * fb.RowBytes), dstRowBytes);
                }
            }
        }

        _flip = nextFlip;
        frame = bitmapTarget;
        width = outW;
        height = outH;
        return true;
    }

    private bool EnsureNativeResources(IntPtr hwnd, int w, int h)
    {
        if (_dcHwnd == hwnd && _captureWidth == w && _captureHeight == h && _memDc != IntPtr.Zero && _hBitmap != IntPtr.Zero)
            return true;

        ReleaseNative();

        var windowDc = GetDC(hwnd);
        if (windowDc == IntPtr.Zero)
            return false;

        // Track owning HWND immediately so ReleaseNative never leaks _windowDc on partial failure.
        _dcHwnd = hwnd;
        _windowDc = windowDc;

        _memDc = CreateCompatibleDC(_windowDc);
        if (_memDc == IntPtr.Zero)
        {
            ReleaseNative();
            return false;
        }

        _hBitmap = CreateCompatibleBitmap(_windowDc, w, h);
        if (_hBitmap == IntPtr.Zero)
        {
            ReleaseNative();
            return false;
        }

        var prevObj = SelectObject(_memDc, _hBitmap);
        if (prevObj == IntPtr.Zero || prevObj == new IntPtr(-1))
        {
            ReleaseNative();
            return false;
        }

        // Track _oldObj immediately so ReleaseNative restores it even if buffer allocation throws.
        _oldObj = prevObj;
        _captureWidth = w;
        _captureHeight = h;
        try
        {
            _pixelBuffer = new byte[w * h * 4];
        }
        catch
        {
            ReleaseNative();
            throw;
        }
        _bmi = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                BiWidth = w,
                BiHeight = -h, // top-down DIB matches Avalonia Bgra8888 directly
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0
            }
        };

        return true;
    }

    private bool EnsureOutputBitmaps(int w, int h)
    {
        if (_outputWidth == w && _outputHeight == h && _front is not null && _back is not null)
            return true;

        var pxSize = new PixelSize(w, h);
        var dpi = new Vector(96, 96);
        _front?.Dispose();
        _back?.Dispose();
        _front = new WriteableBitmap(pxSize, dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);
        _back = new WriteableBitmap(pxSize, dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);
        _outputWidth = w;
        _outputHeight = h;
        _flip = false;
        return true;
    }

    private void InvalidateActiveStrategy()
    {
        _activeSourceHwnd = 0;
        _activeCandidate = null;
    }

    private void ReleaseNative()
    {
        if (_memDc != IntPtr.Zero)
        {
            if (_oldObj != IntPtr.Zero)
            {
                SelectObject(_memDc, _oldObj);
                _oldObj = IntPtr.Zero;
            }
            if (_hBitmap != IntPtr.Zero)
            {
                DeleteObject(_hBitmap);
                _hBitmap = IntPtr.Zero;
            }
            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }

        if (_windowDc != IntPtr.Zero)
        {
            if (_dcHwnd != IntPtr.Zero)
                ReleaseDC(_dcHwnd, _windowDc);
            _windowDc = IntPtr.Zero;
            _dcHwnd = IntPtr.Zero;
        }

        _captureWidth = 0;
        _captureHeight = 0;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            InvalidateActiveStrategy();
            ReleaseNative();
            _front?.Dispose();
            _back?.Dispose();
            _front = null;
            _back = null;
            _outputWidth = 0;
            _outputHeight = 0;
            _pixelBuffer = [];
        }
    }

    private static bool IsValidDimension(int width, int height) =>
        width >= MinCaptureDimension && height >= MinCaptureDimension &&
        width <= MaxCaptureDimension && height <= MaxCaptureDimension;

    private static bool IsValidCrop(int rootWidth, int rootHeight, int cropX, int cropY, int cropWidth, int cropHeight) =>
        IsValidDimension(rootWidth, rootHeight) &&
        IsValidDimension(cropWidth, cropHeight) &&
        cropX >= 0 && cropY >= 0 &&
        cropX + cropWidth <= rootWidth &&
        cropY + cropHeight <= rootHeight;

    private static bool IsLdPlayerTopClass(string? className) =>
        !string.IsNullOrWhiteSpace(className) &&
        (string.Equals(className, "LDPlayerMainFrame", StringComparison.OrdinalIgnoreCase) ||
         className.Contains("LDPlayer", StringComparison.OrdinalIgnoreCase) ||
         className.Contains("dnplayer", StringComparison.OrdinalIgnoreCase));

    private static bool LooksLikeEmulatorClass(string? className) =>
        !string.IsNullOrWhiteSpace(className) &&
        (className.Contains("Qt", StringComparison.OrdinalIgnoreCase) ||
         className.Contains("Render", StringComparison.OrdinalIgnoreCase));

    private static int ScoreRenderChildClass(string? className, string? title)
    {
        if (string.IsNullOrWhiteSpace(className))
            return 1;
        if (string.Equals(className, "RenderWindow", StringComparison.OrdinalIgnoreCase))
            return string.Equals(title?.Trim(), "TheRender", StringComparison.OrdinalIgnoreCase) ? 5 : 4;
        if (string.Equals(className, "subWin", StringComparison.OrdinalIgnoreCase))
            return 3;
        if (className.Contains("Render", StringComparison.OrdinalIgnoreCase))
            return 2;
        return 1;
    }

    private static void AddUnique(List<CaptureCandidate> list, CaptureCandidate candidate)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == candidate)
                return;
        }
        list.Add(candidate);
    }

    private static bool ContainsCandidate(IReadOnlyList<CaptureCandidate> list, CaptureCandidate candidate)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == candidate)
                return true;
        }
        return false;
    }

    private static bool TryGetClientSize(IntPtr hwnd, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!GetClientRect(hwnd, out var rect))
            return false;
        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return width > 0 && height > 0;
    }

    private static bool TryGetWindowRect(IntPtr hwnd, out Rect rect) => GetWindowRect(hwnd, out rect);

    private static bool TryGetWindowSize(IntPtr hwnd, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!GetWindowRect(hwnd, out var rect))
            return false;
        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return width > 0 && height > 0;
    }

    private static bool TryComputeCropOrigin(IntPtr childHwnd, Rect rootWindowRect, out int cropX, out int cropY)
    {
        cropX = 0;
        cropY = 0;
        var origin = new Point { X = 0, Y = 0 };
        if (!ClientToScreen(childHwnd, ref origin))
            return false;
        cropX = origin.X - rootWindowRect.Left;
        cropY = origin.Y - rootWindowRect.Top;
        return cropX >= 0 && cropY >= 0;
    }

    private static List<WindowCandidateInfo> EnumerateTopWindows()
    {
        var results = new List<WindowCandidateInfo>(32);
        var clsBuf = new char[128];
        var titleBuf = new char[256];

        EnumWindows((hwnd, _) =>
        {
            try
            {
                if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd) && TryGetWindowSize(hwnd, out var w, out var h))
                {
                    GetWindowThreadProcessId(hwnd, out var pid);
                    results.Add(new WindowCandidateInfo(
                        Hwnd: hwnd.ToInt64(),
                        Pid: unchecked((int)pid),
                        ClassName: ReadClassName(hwnd, clsBuf),
                        Title: ReadWindowText(hwnd, titleBuf),
                        Width: w,
                        Height: h,
                        IsVisible: true,
                        IsIconic: IsIconic(hwnd)));
                }
            }
            catch
            {
                // Keep enumerating remaining windows on transient access errors.
            }
            return true;
        }, IntPtr.Zero);

        return results;
    }

    private static List<WindowCandidateInfo> EnumerateChildWindows(IntPtr parentHwnd)
    {
        var results = new List<WindowCandidateInfo>(16);
        var clsBuf = new char[128];
        var titleBuf = new char[256];

        EnumChildWindows(parentHwnd, (hwnd, _) =>
        {
            try
            {
                if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd) && TryGetClientSize(hwnd, out var w, out var h))
                {
                    GetWindowThreadProcessId(hwnd, out var pid);
                    results.Add(new WindowCandidateInfo(
                        Hwnd: hwnd.ToInt64(),
                        Pid: unchecked((int)pid),
                        ClassName: ReadClassName(hwnd, clsBuf),
                        Title: ReadWindowText(hwnd, titleBuf),
                        Width: w,
                        Height: h,
                        IsVisible: true,
                        IsIconic: false));
                }
            }
            catch
            {
                // Keep enumerating remaining child windows.
            }
            return true;
        }, IntPtr.Zero);

        return results;
    }

    private static string ReadClassName(IntPtr hwnd, char[] buffer)
    {
        var len = GetClassNameW(hwnd, buffer, buffer.Length);
        return len > 0 ? new string(buffer, 0, Math.Min(len, buffer.Length)) : string.Empty;
    }

    private static string ReadWindowText(IntPtr hwnd, char[] buffer)
    {
        var len = GetWindowTextW(hwnd, buffer, buffer.Length);
        return len > 0 ? new string(buffer, 0, Math.Min(len, buffer.Length)) : string.Empty;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref Point lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, char[] lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbmp,
        uint uStartScan,
        uint cScanLines,
        byte[] lpvBits,
        ref BitmapInfo lpbi,
        uint uUsage);
}
