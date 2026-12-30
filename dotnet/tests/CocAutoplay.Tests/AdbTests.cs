using System.ComponentModel;
using System.Text;
using CocAutoplay.Adb;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class AdbTests
{
    private sealed record RecordedCall(string Executable, IReadOnlyList<string> Arguments, TimeSpan? Timeout);

    private sealed class MockAdbRunner : IAdbRunner
    {
        private readonly Func<string, IReadOnlyList<string>, AdbCommandResult> _handler;

        public List<RecordedCall> Calls { get; } = [];

        public MockAdbRunner(Func<string, IReadOnlyList<string>, AdbCommandResult> handler)
        {
            _handler = handler;
        }

        public Task<AdbCommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(new RecordedCall(executable, arguments.ToArray(), timeout));
            return Task.FromResult(_handler(executable, arguments));
        }
    }

    private static AdbCommandResult Ok(string text = "") => new(0, Encoding.UTF8.GetBytes(text), string.Empty);

    private static AdbCommandResult OkBytes(byte[] bytes) => new(0, bytes, string.Empty);

    private static AdbCommandResult Fail(int exitCode, string stderr) => new(exitCode, [], stderr);

    private static AdbDevice CreateDevice(MockAdbRunner runner, string serial = "127.0.0.1:5555", int? serverPort = null) =>
        new(serial, "adb.exe", runner, serverPort, killDelay: TimeSpan.Zero, startDelay: TimeSpan.Zero);

    [Fact]
    public void ParseOnlineDevices_HandlesCrlfDaemonBannersAndStates()
    {
        const string output =
            "* daemon not running; starting now at tcp:15037\r\n" +
            "* daemon started successfully\r\n" +
            "ignored-before-header\tdevice\r\n" +
            "List of devices attached\r\n" +
            "127.0.0.1:5555\tdevice\r\n" +
            "127.0.0.1:5557\toffline\r\n" +
            "127.0.0.1:5559\tunauthorized\r\n" +
            "emulator-5556   device product:ld model:phone\r\n" +
            "127.0.0.1:5555\tdevice\r\n" +
            "\r\n";

        var devices = AdbDevice.ParseOnlineDevices(output);

        Assert.Equal(["127.0.0.1:5555", "emulator-5556"], devices);
    }

    [Fact]
    public async Task ListOnlineDevicesAsync_PassesServerPortWhenConfigured()
    {
        var runner = new MockAdbRunner((_, _) =>
            Ok("List of devices attached\n127.0.0.1:5555\tdevice\n"));
        var device = CreateDevice(runner, serverPort: 15037);

        var online = await device.ListOnlineDevicesAsync();

        Assert.Equal(["127.0.0.1:5555"], online);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("adb.exe", call.Executable);
        Assert.Equal(["-P", "15037", "devices"], call.Arguments);
    }

    [Fact]
    public async Task ListOnlineDevicesAsync_ThrowsOnNonZeroExit()
    {
        var runner = new MockAdbRunner((_, _) => Fail(1, "server error"));
        var device = CreateDevice(runner);

        await Assert.ThrowsAsync<AdbException>(() => device.ListOnlineDevicesAsync());
    }

    [Fact]
    public async Task OtherOnlineDevicesAsync_ExcludesSelfAndReturnsNullOnFailure()
    {
        var okRunner = new MockAdbRunner((_, _) =>
            Ok("List of devices attached\r\n127.0.0.1:5555\tdevice\r\n127.0.0.1:5557\tdevice\r\n127.0.0.1:5559\toffline\r\n"));
        var okDevice = CreateDevice(okRunner, serial: "127.0.0.1:5555");

        var others = await okDevice.OtherOnlineDevicesAsync();
        Assert.NotNull(others);
        Assert.Equal(["127.0.0.1:5557"], others);

        var failRunner = new MockAdbRunner((_, _) => Fail(1, "cannot connect to daemon"));
        var failDevice = CreateDevice(failRunner);

        Assert.Null(await failDevice.OtherOnlineDevicesAsync());
    }

    [Fact]
    public async Task RestartServerIfAloneAsync_SkipsKillServerWhenSiblingOnline()
    {
        var runner = new MockAdbRunner((_, _) =>
            Ok("* daemon started successfully\r\n" +
               "List of devices attached\r\n" +
               "127.0.0.1:5555\tdevice\r\n" +
               "127.0.0.1:5557\tdevice\r\n"));
        var device = CreateDevice(runner, serial: "127.0.0.1:5555", serverPort: 15037);

        var restarted = await device.RestartServerIfAloneAsync();

        Assert.False(restarted);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(["-P", "15037", "devices"], call.Arguments);
        Assert.DoesNotContain(runner.Calls, c => c.Arguments.Contains("kill-server"));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("win32")]
    [InlineData("timeout")]
    [InlineData("invalid")]
    public async Task RestartServerIfAloneAsync_SkipsKillServerOnIoOrLaunchFailure(string failureKind)
    {
        Exception ex = failureKind switch
        {
            "io" => new IOException("pipe broken"),
            "win32" => new Win32Exception("adb not found"),
            "timeout" => new TimeoutException("timed out"),
            "invalid" => new InvalidOperationException("failed to start"),
            _ => throw new ArgumentOutOfRangeException(nameof(failureKind)),
        };

        var runner = new MockAdbRunner((_, _) => throw ex);
        var device = CreateDevice(runner);

        var restarted = await device.RestartServerIfAloneAsync();

        Assert.False(restarted);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(["devices"], call.Arguments);
        Assert.DoesNotContain(runner.Calls, c => c.Arguments.Contains("kill-server"));
    }

    [Theory]
    [InlineData("List of devices attached\r\n127.0.0.1:5555\tdevice\r\n")]
    [InlineData("List of devices attached\r\n127.0.0.1:5555\toffline\r\n")]
    [InlineData("List of devices attached\r\n")]
    public async Task RestartServerIfAloneAsync_RestartsWhenAloneOrNoSiblingsOnline(string devicesOutput)
    {
        var runner = new MockAdbRunner((_, args) =>
            args.Contains("devices") ? Ok(devicesOutput) : Ok());
        var device = CreateDevice(runner, serial: "127.0.0.1:5555", serverPort: 15037);

        var restarted = await device.RestartServerIfAloneAsync();

        Assert.True(restarted);
        Assert.Equal(3, runner.Calls.Count);
        Assert.Equal(["-P", "15037", "devices"], runner.Calls[0].Arguments);
        Assert.Equal(["-P", "15037", "kill-server"], runner.Calls[1].Arguments);
        Assert.Equal(["-P", "15037", "start-server"], runner.Calls[2].Arguments);
    }

    [Fact]
    public async Task RestartServerIfAloneAsync_RestartsWhenDevicesCommandExitsNonZero()
    {
        var runner = new MockAdbRunner((_, args) =>
            args.Contains("devices") ? Fail(1, "daemon wedged") : Ok());
        var device = CreateDevice(runner);

        var restarted = await device.RestartServerIfAloneAsync();

        Assert.True(restarted);
        Assert.Equal(3, runner.Calls.Count);
        Assert.Equal(["devices"], runner.Calls[0].Arguments);
        Assert.Equal(["kill-server"], runner.Calls[1].Arguments);
        Assert.Equal(["start-server"], runner.Calls[2].Arguments);
    }

    [Fact]
    public async Task RestartServerIfAloneAsync_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var runner = new MockAdbRunner((_, _) => Ok());
        var device = CreateDevice(runner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.RestartServerIfAloneAsync(cts.Token));
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("com.supercell.clashofclans", false)]
    [InlineData("COM.SUPERCELL.CLASHOFCLANS", false)]
    [InlineData("android", false)]
    [InlineData("com.android.systemui", false)]
    [InlineData("com.android.settings", false)]
    [InlineData("COM.ANDROID.SETTINGS", false)]
    [InlineData("com.android.launcher3", false)]
    [InlineData("com.ldmnq.launcher3", false)]
    [InlineData("app.lawnchair", false)]
    [InlineData("com.ldmnq.helper", false)]
    [InlineData("com.bluestacks.appmart", false)]
    [InlineData("com.bignox.app.store", false)]
    [InlineData("com.android.chrome", true)]
    [InlineData("com.android.vending", true)]
    [InlineData("org.mozilla.firefox", true)]
    [InlineData("com.opera.browser", true)]
    [InlineData("com.android.ld.appstore", true)]
    public void PackageGuard_MatchesPythonRules(string? front, bool expectedIntruder)
    {
        Assert.Equal(expectedIntruder, PackageGuard.IsIntruderPackage(front, "com.supercell.clashofclans"));
    }

    [Theory]
    [InlineData("  mCurrentFocus=Window{abc u0 com.supercell.clashofclans/com.supercell.titan.GameApp}\r\n", "com.supercell.clashofclans")]
    [InlineData("  mFocusedApp=ActivityRecord{123 u0 Panel:com.android.chrome/org.chromium.chrome.browser.ChromeTabbedActivity}\n", "com.android.chrome")]
    [InlineData("  mCurrentFocus=null\r\n", "")]
    [InlineData("", "")]
    public async Task GetForegroundPackageAsync_ParsesWindowFocus(string dumpsysOutput, string expected)
    {
        var runner = new MockAdbRunner((_, _) => Ok(dumpsysOutput));
        var device = CreateDevice(runner);

        var front = await device.GetForegroundPackageAsync();

        Assert.Equal(expected, front);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(["-s", "127.0.0.1:5555", "shell", "dumpsys", "window"], call.Arguments);
    }

    [Fact]
    public async Task StopAppAsync_AllowsSafePackagesAndBlocksProtectedOrUnsafeNames()
    {
        var runner = new MockAdbRunner((_, _) => Ok());
        var device = CreateDevice(runner);

        await device.StopAppAsync("com.android.chrome");
        await device.StopAppAsync("com.supercell.clashofclans");

        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(["-s", "127.0.0.1:5555", "shell", "am", "force-stop", "com.android.chrome"], runner.Calls[0].Arguments);
        Assert.Equal(["-s", "127.0.0.1:5555", "shell", "am", "force-stop", "com.supercell.clashofclans"], runner.Calls[1].Arguments);

        await Assert.ThrowsAsync<InvalidOperationException>(() => device.StopAppAsync("android"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.StopAppAsync("com.android.systemui"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => device.StopAppAsync("com.ldmnq.launcher3"));
        await Assert.ThrowsAsync<ArgumentException>(() => device.StopAppAsync("com.bad;reboot"));
        await Assert.ThrowsAsync<ArgumentException>(() => device.StopAppAsync("com.bad && id"));
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public async Task TapSwipeAndScreencap_InvokeExpectedAdbCommands()
    {
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01];
        var runner = new MockAdbRunner((_, args) =>
            args.Contains("screencap") ? OkBytes(fakePng) : Ok());
        var device = CreateDevice(runner);

        await device.TapAsync(120, 340);
        await device.SwipeAsync(10, 20, 300, 400);
        var png = await device.ScreencapAsync();

        Assert.Equal(fakePng, png);
        Assert.Equal(["-s", "127.0.0.1:5555", "shell", "input", "tap", "120", "340"], runner.Calls[0].Arguments);
        Assert.Equal(["-s", "127.0.0.1:5555", "shell", "input", "swipe", "10", "20", "300", "400", "300"], runner.Calls[1].Arguments);
        Assert.Equal(["-s", "127.0.0.1:5555", "exec-out", "screencap", "-p"], runner.Calls[2].Arguments);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => device.TapAsync(-1, 5));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => device.SwipeAsync(0, 0, 10, 10, -50));

        var emptyRunner = new MockAdbRunner((_, _) => OkBytes([]));
        await Assert.ThrowsAsync<AdbException>(() => CreateDevice(emptyRunner).ScreencapAsync());
    }

    [Fact]
    public void LdPlayerManager_ParseList2_ParsesValidRowsAndSkipsMalformed()
    {
        const string output =
            "header,row,ignored\r\n" +
            "0,Farm 1,100,200,1,4321,5432,1280,720,240\r\n" +
            "1,Farm 2,0,0,0,-1,-1,1280,720,240\r\n" +
            "bad,row,0,0,1,1,2,1280,720,240\r\n" +
            "2,Short,0,0\r\n" +
            "-1,Negative,0,0,0,-1,-1,1280,720,240\r\n" +
            "3,BadPid,0,0,1,notanint,2,1280,720,240\r\n" +
            "4,Farm 5,300,400,1,7777,8888,960,540,160\n";

        var instances = LdPlayerManager.ParseList2(output);

        Assert.Equal(3, instances.Count);
        Assert.Equal(new EmulatorInstance(0, "Farm 1", "127.0.0.1:5555", true, 4321, 5432, 1280, 720, 240, 100, 200), instances[0]);
        Assert.Equal(new EmulatorInstance(1, "Farm 2", "127.0.0.1:5557", false, -1, -1, 1280, 720, 240, 0, 0), instances[1]);
        Assert.Equal(new EmulatorInstance(4, "Farm 5", "127.0.0.1:5563", true, 7777, 8888, 960, 540, 160, 300, 400), instances[2]);
    }

    [Fact]
    public async Task LdPlayerManager_ListInstancesAsync_IsReadOnlyAndParsesOutput()
    {
        var runner = new MockAdbRunner((_, _) =>
            Ok("0,LDPlayer,12,34,1,9001,9002,1280,720,240\r\n"));
        var manager = new LdPlayerManager(@"C:\LDPlayer\LDPlayer9\ldconsole.exe", runner);

        var instances = await manager.ListInstancesAsync();

        var call = Assert.Single(runner.Calls);
        Assert.Equal(@"C:\LDPlayer\LDPlayer9\ldconsole.exe", call.Executable);
        Assert.Equal(["list2"], call.Arguments);
        var inst = Assert.Single(instances);
        Assert.Equal(0, inst.Index);
        Assert.Equal("LDPlayer", inst.Title);
        Assert.Equal("127.0.0.1:5555", inst.Serial);
        Assert.True(inst.IsRunning);
        Assert.Equal(9001, inst.Pid);
    }

    [Fact]
    public async Task LdPlayerManager_ListInstancesAsync_ThrowsOnNonZeroExit()
    {
        var runner = new MockAdbRunner((_, _) => Fail(2, "console error"));
        var manager = new LdPlayerManager("ldconsole.exe", runner);

        await Assert.ThrowsAsync<AdbException>(() => manager.ListInstancesAsync());
    }
}
