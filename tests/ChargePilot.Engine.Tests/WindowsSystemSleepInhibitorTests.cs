using ChargePilot.Engine;
using System.Runtime.InteropServices;

namespace ChargePilot.Engine.Tests;

public sealed class WindowsSystemSleepInhibitorTests
{
    [Fact]
    public void NativeConstantsAndReasonContextMatchWindowsAbi()
    {
        Assert.Equal(1, WindowsPowerRequestNativeApi.PowerRequestSystemRequired);
        Assert.Equal(nint.Size == 8 ? 32 : 24, Marshal.SizeOf<ReasonContext>());
        Assert.Equal(nint.Size == 8 ? 24 : 16, Marshal.SizeOf<DetailedReasonContext>());
        Assert.Equal(8, Marshal.OffsetOf<ReasonContext>(nameof(ReasonContext.Reason)).ToInt32());
        Assert.Equal(
            nint.Size == 8 ? 16 : 12,
            Marshal.OffsetOf<DetailedReasonContext>(nameof(DetailedReasonContext.ReasonStrings)).ToInt32());
        Assert.Equal(
            Marshal.OffsetOf<ReasonContextUnion>(nameof(ReasonContextUnion.Detailed)),
            Marshal.OffsetOf<ReasonContextUnion>(nameof(ReasonContextUnion.SimpleReasonString)));
    }

    [Fact]
    public async Task AcquireAndReleaseUseOneHandleBasedSystemRequest()
    {
        var native = new FakeWindowsPowerRequestNativeApi();
        await using var inhibitor = new WindowsSystemSleepInhibitor(native);

        var acquired = await inhibitor.SetActiveAsync(true, "supervised charge boost");

        Assert.True(acquired.Succeeded);
        Assert.True(acquired.Active);
        Assert.True(inhibitor.IsActive);
        Assert.Null(inhibitor.LastError);
        Assert.Equal(
            ["create:supervised charge boost", "set-system:42"],
            native.Calls);

        var released = await inhibitor.SetActiveAsync(false, "boost ended");

        Assert.True(released.Succeeded);
        Assert.False(released.Active);
        Assert.False(inhibitor.IsActive);
        Assert.Null(inhibitor.LastError);
        Assert.Equal(
            [
                "create:supervised charge boost",
                "set-system:42",
                "clear-system:42",
                "close:42",
            ],
            native.Calls);
    }

    [Fact]
    public async Task RepeatedAcquireAndReleaseAreIdempotent()
    {
        var native = new FakeWindowsPowerRequestNativeApi();
        await using var inhibitor = new WindowsSystemSleepInhibitor(native);

        await inhibitor.SetActiveAsync(true, "first reason");
        var repeatedAcquire = await inhibitor.SetActiveAsync(true, "second reason");
        await inhibitor.SetActiveAsync(false, "first release");
        var repeatedRelease = await inhibitor.SetActiveAsync(false, "second release");

        Assert.True(repeatedAcquire.Succeeded);
        Assert.True(repeatedAcquire.Active);
        Assert.True(repeatedRelease.Succeeded);
        Assert.False(repeatedRelease.Active);
        Assert.Equal(1, native.Calls.Count(call => call.StartsWith("create:", StringComparison.Ordinal)));
        Assert.Equal(1, native.Calls.Count(call => call.StartsWith("set-system:", StringComparison.Ordinal)));
        Assert.Equal(1, native.Calls.Count(call => call.StartsWith("clear-system:", StringComparison.Ordinal)));
        Assert.Equal(1, native.Calls.Count(call => call.StartsWith("close:", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task CreateFailureCapturesWin32ErrorWithoutUsingInvalidHandle(long invalidHandle)
    {
        var native = new FakeWindowsPowerRequestNativeApi
        {
            CreateHandle = new nint(invalidHandle),
            CreateErrorCode = 5,
        };
        await using var inhibitor = new WindowsSystemSleepInhibitor(native);

        var result = await inhibitor.SetActiveAsync(true, "charge boost");

        Assert.False(result.Succeeded);
        Assert.False(result.Active);
        Assert.False(inhibitor.IsActive);
        Assert.Contains("PowerCreateRequest", result.Error, StringComparison.Ordinal);
        Assert.Contains("Windows error 5", result.Error, StringComparison.Ordinal);
        Assert.Equal(result.Error, inhibitor.LastError);
        Assert.Equal(["create:charge boost"], native.Calls);
    }

    [Fact]
    public async Task SetFailureClosesRequestHandleAndCapturesBothFailures()
    {
        var native = new FakeWindowsPowerRequestNativeApi
        {
            SetSucceeds = false,
            SetErrorCode = 87,
            CloseSucceeds = false,
            CloseErrorCode = 6,
        };
        await using var inhibitor = new WindowsSystemSleepInhibitor(native);

        var result = await inhibitor.SetActiveAsync(true, "charge boost");

        Assert.False(result.Succeeded);
        Assert.False(result.Active);
        Assert.False(inhibitor.IsActive);
        Assert.Contains("PowerSetRequest(SystemRequired)", result.Error, StringComparison.Ordinal);
        Assert.Contains("Windows error 87", result.Error, StringComparison.Ordinal);
        Assert.Contains("CloseHandle(power request)", result.Error, StringComparison.Ordinal);
        Assert.Contains("Windows error 6", result.Error, StringComparison.Ordinal);
        Assert.Equal(
            ["create:charge boost", "set-system:42", "close:42"],
            native.Calls);
    }

    [Fact]
    public async Task ClearFailureStillClosesHandleAndReportsInactive()
    {
        var native = new FakeWindowsPowerRequestNativeApi
        {
            ClearSucceeds = false,
            ClearErrorCode = 31,
        };
        await using var inhibitor = new WindowsSystemSleepInhibitor(native);
        await inhibitor.SetActiveAsync(true, "charge boost");

        var result = await inhibitor.SetActiveAsync(false, "target reached");

        Assert.False(result.Succeeded);
        Assert.False(result.Active);
        Assert.False(inhibitor.IsActive);
        Assert.Contains("PowerClearRequest(SystemRequired)", result.Error, StringComparison.Ordinal);
        Assert.Contains("Windows error 31", result.Error, StringComparison.Ordinal);
        Assert.Equal("close:42", native.Calls[^1]);
    }

    [Fact]
    public async Task DisposeClearsAndClosesActiveRequestEvenWhenClearFails()
    {
        var native = new FakeWindowsPowerRequestNativeApi
        {
            ClearSucceeds = false,
            ClearErrorCode = 31,
        };
        var inhibitor = new WindowsSystemSleepInhibitor(native);
        await inhibitor.SetActiveAsync(true, "charge boost");

        await inhibitor.DisposeAsync();
        await inhibitor.DisposeAsync();

        Assert.False(inhibitor.IsActive);
        Assert.Contains("PowerClearRequest(SystemRequired)", inhibitor.LastError, StringComparison.Ordinal);
        Assert.Equal(1, native.Calls.Count(call => call == "clear-system:42"));
        Assert.Equal(1, native.Calls.Count(call => call == "close:42"));
    }

    [Fact]
    public async Task UnsupportedPlatformFailsAcquireGracefullyAndAllowsNoOpRelease()
    {
        var native = new FakeWindowsPowerRequestNativeApi { IsSupported = false };
        await using var inhibitor = new WindowsSystemSleepInhibitor(native);

        var acquire = await inhibitor.SetActiveAsync(true, "charge boost");

        Assert.False(acquire.Succeeded);
        Assert.False(acquire.Active);
        Assert.Contains("only on Windows", acquire.Error, StringComparison.Ordinal);
        Assert.False(inhibitor.IsActive);
        Assert.Empty(native.Calls);

        var release = await inhibitor.SetActiveAsync(false, "release");

        Assert.True(release.Succeeded);
        Assert.False(release.Active);
        Assert.Null(inhibitor.LastError);
        Assert.Empty(native.Calls);
    }

    [Fact]
    public async Task CancelledAcquireMakesNoNativeCall()
    {
        var native = new FakeWindowsPowerRequestNativeApi();
        await using var inhibitor = new WindowsSystemSleepInhibitor(native);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await inhibitor.SetActiveAsync(true, "charge boost", cancellation.Token));

        Assert.Empty(native.Calls);
        Assert.False(inhibitor.IsActive);
    }

    private sealed class FakeWindowsPowerRequestNativeApi : IWindowsPowerRequestNativeApi
    {
        public bool IsSupported { get; set; } = true;

        public nint CreateHandle { get; set; } = new(42);

        public int CreateErrorCode { get; set; }

        public bool SetSucceeds { get; set; } = true;

        public int SetErrorCode { get; set; }

        public bool ClearSucceeds { get; set; } = true;

        public int ClearErrorCode { get; set; }

        public bool CloseSucceeds { get; set; } = true;

        public int CloseErrorCode { get; set; }

        public List<string> Calls { get; } = [];

        public nint PowerCreateRequest(string reason, out int errorCode)
        {
            Calls.Add($"create:{reason}");
            errorCode = CreateErrorCode;
            return CreateHandle;
        }

        public bool PowerSetSystemRequired(nint powerRequestHandle, out int errorCode)
        {
            Calls.Add($"set-system:{powerRequestHandle}");
            errorCode = SetErrorCode;
            return SetSucceeds;
        }

        public bool PowerClearSystemRequired(nint powerRequestHandle, out int errorCode)
        {
            Calls.Add($"clear-system:{powerRequestHandle}");
            errorCode = ClearErrorCode;
            return ClearSucceeds;
        }

        public bool CloseHandle(nint handle, out int errorCode)
        {
            Calls.Add($"close:{handle}");
            errorCode = CloseErrorCode;
            return CloseSucceeds;
        }
    }
}
