using CocAutoplay.Adb;
using CocAutoplay.App.Services;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class CaptureAndRosterTests
{
    [Fact]
    public void SelectBestTopWindow_PrefersPidAndLdPlayerClassOverTitleSubstring()
    {
        var windows = new WindowCandidateInfo[]
        {
            new(100, 9999, "Chrome_WidgetWin_1", "COCFARM-2", 1200, 800, IsVisible: true, IsIconic: false),
            new(200, 15356, "Qt5152QWindowIcon", "Helper", 860, 672, IsVisible: true, IsIconic: false),
            new(300, 15356, "LDPlayerMainFrame", "COCFARM-2", 896, 712, IsVisible: true, IsIconic: false),
            new(400, 12000, "LDPlayerMainFrame", "LDPlayer", 896, 712, IsVisible: true, IsIconic: false),
        };

        var matched = NativeWindowCapture.SelectBestTopWindow(windows, vmPid: 15356, vmBoxPid: 18000, expectedTitle: "COCFARM-2");

        Assert.NotNull(matched);
        Assert.Equal(300, matched.Hwnd);
    }

    [Fact]
    public void SelectBestTopWindow_FallsBackToTitleMatchOnlyForEmulatorClasses()
    {
        var windows = new WindowCandidateInfo[]
        {
            new(101, 4444, "CabinetWClass", "COCFARM-2", 1000, 700, IsVisible: true, IsIconic: false),
            new(102, 5555, "ConsoleWindowClass", "COCFARM-2", 1000, 700, IsVisible: true, IsIconic: false),
            new(103, 6666, "LDPlayerMainFrame", "LDPlayer", 896, 712, IsVisible: true, IsIconic: false),
            new(104, 7777, "LDPlayerMainFrame", "COCFARM-2", 896, 712, IsVisible: true, IsIconic: false),
        };

        var matched = NativeWindowCapture.SelectBestTopWindow(windows, vmPid: -1, vmBoxPid: -1, expectedTitle: "COCFARM-2");

        Assert.NotNull(matched);
        Assert.Equal(104, matched.Hwnd);
    }

    [Fact]
    public void SelectBestTopWindow_RejectsHiddenAndDegenerateWindows()
    {
        var windows = new WindowCandidateInfo[]
        {
            new(201, 15356, "LDPlayerMainFrame", "COCFARM-2", 896, 712, IsVisible: false, IsIconic: false),
            new(202, 15356, "LDPlayerMainFrame", "COCFARM-2", 32, 32, IsVisible: true, IsIconic: false),
        };

        var matched = NativeWindowCapture.SelectBestTopWindow(windows, vmPid: 15356, vmBoxPid: -1, expectedTitle: "COCFARM-2");

        Assert.Null(matched);
    }

    [Fact]
    public void SelectBestTopWindow_MatchesVmBoxPidAndPrefersNonMinimizedWindow()
    {
        var windows = new WindowCandidateInfo[]
        {
            new(301, 18000, "LDPlayerMainFrame", "COCFARM-2", 896, 712, IsVisible: true, IsIconic: true),
            new(302, 18000, "LDPlayerMainFrame", "COCFARM-2", 896, 712, IsVisible: true, IsIconic: false),
        };

        var matched = NativeWindowCapture.SelectBestTopWindow(windows, vmPid: 15356, vmBoxPid: 18000, expectedTitle: "COCFARM-2");

        Assert.NotNull(matched);
        Assert.Equal(302, matched.Hwnd);
    }

    [Fact]
    public void SelectBestRenderChild_PrefersTheRenderThenSubWinThenLargestVisibleChild()
    {
        var children = new WindowCandidateInfo[]
        {
            new(10, 15356, "Static", "Toolbar", 860, 40, IsVisible: true, IsIconic: false),
            new(11, 15356, "RenderWindow", "TheRender", 860, 672, IsVisible: false, IsIconic: false),
            new(12, 15356, "Qt5QWindowIcon", "Chrome", 860, 672, IsVisible: true, IsIconic: false),
            new(13, 15356, "subWin", "sub", 860, 672, IsVisible: true, IsIconic: false),
            new(14, 15356, "RenderWindow", "TheRender", 860, 672, IsVisible: true, IsIconic: false),
        };

        var best = NativeWindowCapture.SelectBestRenderChild(children);
        Assert.NotNull(best);
        Assert.Equal(14, best.Hwnd);

        var withoutRenderWindow = children.Where(static c => c.Hwnd != 14).ToArray();
        var second = NativeWindowCapture.SelectBestRenderChild(withoutRenderWindow);
        Assert.NotNull(second);
        Assert.Equal(13, second.Hwnd);
    }

    [Fact]
    public void LdPlayerList2_ParsesZeroBasedIndexForCocFarm2()
    {
        const string list2 =
            "0,LDPlayer,1001,1002,0,-1,-1,860,672,240\r\n" +
            "1,COCFARM-2,0,0,1,15356,18220,860,672,240\r\n";

        var parsed = LdPlayerManager.ParseList2(list2);

        Assert.Equal(2, parsed.Count);
        Assert.Equal(1, parsed[1].Index);
        Assert.Equal("COCFARM-2", parsed[1].Title);
        Assert.Equal("127.0.0.1:5557", parsed[1].Serial);
        Assert.Equal(15356, parsed[1].Pid);
        Assert.Equal(0, parsed[1].TopHwnd);
        Assert.Equal(0, parsed[1].BindHwnd);
        Assert.True(parsed[1].IsRunning);
    }

    [Fact]
    public void IsRegionBlankBgra_RejectsAllZeroAndOpaqueBlackFrames()
    {
        const int w = 128;
        const int h = 96;
        var allZero = new byte[w * h * 4];
        var opaqueBlack = new byte[w * h * 4];
        for (var i = 3; i < opaqueBlack.Length; i += 4)
            opaqueBlack[i] = 255;

        Assert.True(NativeWindowCapture.IsRegionBlankBgra(allZero, w, 0, 0, w, h));
        Assert.True(NativeWindowCapture.IsRegionBlankBgra(opaqueBlack, w, 0, 0, w, h));
        Assert.True(NativeWindowCapture.IsRegionBlankBgra(opaqueBlack, w, -1, 0, w, h));
        Assert.True(NativeWindowCapture.IsRegionBlankBgra(opaqueBlack, w, 10, 0, w, h));
    }

    [Fact]
    public void IsRegionBlankBgra_AcceptsSingleNonBlackPixelEvenOutsideCoarseStride()
    {
        const int w = 128;
        const int h = 96;
        var buffer = new byte[w * h * 4];
        // Pixel (3, 5) falls between coarse 32-step sample coordinates (0, 4, 8...).
        var idx = ((5 * w) + 3) * 4;
        buffer[idx + 2] = 12; // R channel

        Assert.False(NativeWindowCapture.IsRegionBlankBgra(buffer, w, 0, 0, w, h));
    }

    [Fact]
    public void IsRegionBlankBgra_InspectsOnlyCropSubRegion()
    {
        const int w = 200;
        const int h = 150;
        var buffer = new byte[w * h * 4];
        // Non-black parent title bar pixel at y=5, x=20.
        var titleIdx = ((5 * w) + 20) * 4;
        buffer[titleIdx + 1] = 220;

        Assert.False(NativeWindowCapture.IsRegionBlankBgra(buffer, w, 0, 0, w, h));
        // Cropped child area below title bar is completely black -> must be rejected!
        Assert.True(NativeWindowCapture.IsRegionBlankBgra(buffer, w, 0, 40, 160, 100));

        // Add one non-black pixel inside the crop area -> accepted!
        var innerIdx = ((80 * w) + 40) * 4;
        buffer[innerIdx] = 200;
        Assert.False(NativeWindowCapture.IsRegionBlankBgra(buffer, w, 0, 40, 160, 100));
    }

    [Fact]
    public void BuildCandidateList_PrefersRenderChildThenRootCropThenParent()
    {
        var list = NativeWindowCapture.BuildCandidateList(
            hwnd: 500,
            clientWidth: 896,
            clientHeight: 712,
            preferredChildHwnd: 501,
            childWidth: 860,
            childHeight: 672,
            rootHwnd: 500,
            rootWidth: 896,
            rootHeight: 712,
            cropX: 0,
            cropY: 40);

        Assert.Equal(501, list[0].Hwnd);
        Assert.Equal(NativeWindowCapture.PwRenderFullContent, list[0].Flags);
        Assert.False(list[0].IsRootCrop);

        Assert.Contains(list, c => c.Hwnd == 501 && c.Flags == NativeWindowCapture.PwClientAndFullContent);
        Assert.Contains(list, c => c.Hwnd == 501 && c.Flags == NativeWindowCapture.PwClientOnly);
        Assert.Contains(list, c => c.Hwnd == 501 && c.Flags == 0);

        var cropIdx = list.ToList().FindIndex(c => c.Hwnd == 500 && c.IsRootCrop && c.CropY == 40 && c.OutputWidth == 860 && c.OutputHeight == 672);
        var parentIdx = list.ToList().FindIndex(c => c.Hwnd == 500 && !c.IsRootCrop);
        Assert.True(cropIdx > 3);
        Assert.True(parentIdx > cropIdx);
    }

    [Fact]
    public void BuildCandidateList_ChildHwndIncludesRootCropFallback()
    {
        var list = NativeWindowCapture.BuildCandidateList(
            hwnd: 601,
            clientWidth: 860,
            clientHeight: 672,
            preferredChildHwnd: 0,
            childWidth: 0,
            childHeight: 0,
            rootHwnd: 600,
            rootWidth: 896,
            rootHeight: 712,
            cropX: 0,
            cropY: 40);

        Assert.Equal(601, list[0].Hwnd);
        Assert.Equal(NativeWindowCapture.PwRenderFullContent, list[0].Flags);
        Assert.Contains(list, c => c.Hwnd == 600 && c.IsRootCrop && c.Flags == NativeWindowCapture.PwRenderFullContent && c.OutputWidth == 860 && c.OutputHeight == 672);
        Assert.Contains(list, c => c.Hwnd == 600 && c.IsRootCrop && c.Flags == 0);
    }

    [Fact]
    public void TryExecuteCapturePlan_FallsBackCachesAndRecoversWithoutPermanentLockout()
    {
        var candidates = NativeWindowCapture.BuildCandidateList(
            hwnd: 701,
            clientWidth: 860,
            clientHeight: 672,
            preferredChildHwnd: 0,
            childWidth: 0,
            childHeight: 0,
            rootHwnd: 700,
            rootWidth: 896,
            rootHeight: 712,
            cropX: 0,
            cropY: 40);

        var cachedSource = 0L;
        CaptureCandidate? cached = null;
        var rootCrop = candidates.First(c => c.IsRootCrop && c.Flags == NativeWindowCapture.PwRenderFullContent);
        var attempts = new List<CaptureCandidate>();

        // 1) Direct child flags fail/blank -> falls back to root-crop.
        var ok1 = NativeWindowCapture.TryExecuteCapturePlan(
            701, candidates, ref cachedSource, ref cached,
            c => { attempts.Add(c); return c == rootCrop; },
            out var winner1);
        Assert.True(ok1);
        Assert.Equal(rootCrop, winner1);
        Assert.Equal(rootCrop, cached);
        Assert.True(attempts.Count > 1);

        // 2) Next frame uses cached root-crop in a single attempt (no wasted probing).
        attempts.Clear();
        var ok2 = NativeWindowCapture.TryExecuteCapturePlan(
            701, candidates, ref cachedSource, ref cached,
            c => { attempts.Add(c); return c == rootCrop; },
            out var winner2);
        Assert.True(ok2);
        Assert.Equal(rootCrop, winner2);
        Assert.Single(attempts);

        // 3) Transient total failure clears cache without locking out future retries.
        attempts.Clear();
        var ok3 = NativeWindowCapture.TryExecuteCapturePlan(
            701, candidates, ref cachedSource, ref cached,
            c => { attempts.Add(c); return false; },
            out _);
        Assert.False(ok3);
        Assert.Null(cached);
        Assert.Equal(0L, cachedSource);
        Assert.Equal(candidates.Count, attempts.Count); // Never double-tries the failed cached candidate.

        // 4) Recovery: primary PW_RENDERFULLCONTENT works again on next tick and becomes cached.
        attempts.Clear();
        var ok4 = NativeWindowCapture.TryExecuteCapturePlan(
            701, candidates, ref cachedSource, ref cached,
            c => { attempts.Add(c); return c == candidates[0]; },
            out var winner4);
        Assert.True(ok4);
        Assert.Equal(candidates[0], winner4);
        Assert.Equal(candidates[0], cached);
        Assert.Single(attempts);
    }

    [Fact]
    public void Dispose_IsIdempotentAndRejectsSubsequentCaptures()
    {
        using var capture = new NativeWindowCapture();
        capture.Dispose();
        capture.Dispose();

        var ok = capture.CaptureIntoNextFrame(12345, out var frame, out var width, out var height);

        Assert.False(ok);
        Assert.Null(frame);
        Assert.Equal(0, width);
        Assert.Equal(0, height);
    }
}
