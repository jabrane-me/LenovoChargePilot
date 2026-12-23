using ChargePilot.Core;
using ChargePilot.Lenovo;
using ChargePilot.Lenovo.PowerBattery;

namespace ChargePilot.Lenovo.Tests;

public sealed class PowerBatteryBackendTests
{
    [Fact]
    public async Task ConservationRestoreProceedsWhenPreWriteRawModeIsUnknown()
    {
        var controller = new StubNativeController(initialRawMode: 99, writeDelayReads: 0);
        using var backend = new PowerBatteryBackend(
            @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\1.0.13.102\PowerBattery.dll",
            controller,
            verificationPollInterval: TimeSpan.FromMilliseconds(5));

        ModeSetResult result = await backend.SetAsync(
            ChargingMode.Conservation,
            new ModeWriteOptions(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2)));

        Assert.True(result.WriteAttempted);
        Assert.True(result.ReadBackVerified);
        Assert.Null(result.BeforeMode);
        Assert.Equal(99, result.BeforeRawMode);
        Assert.Equal(ChargingMode.Conservation, result.ReadBackMode);
        Assert.Equal(1, controller.WriteCount);
    }

    [Theory]
    [InlineData(ChargingMode.Normal)]
    [InlineData(ChargingMode.Rapid)]
    public async Task ProtectionReducingWriteIsBlockedWhenPreWriteRawModeIsUnknown(ChargingMode mode)
    {
        var controller = new StubNativeController(initialRawMode: 99, writeDelayReads: 0);
        using var backend = new PowerBatteryBackend(
            @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\1.0.13.102\PowerBattery.dll",
            controller,
            verificationPollInterval: TimeSpan.FromMilliseconds(5));

        ModeSetResult result = await backend.SetAsync(
            mode,
            new ModeWriteOptions(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2)));

        Assert.False(result.WriteAttempted);
        Assert.False(result.ReadBackVerified);
        Assert.Equal(99, result.BeforeRawMode);
        Assert.Equal(0, controller.WriteCount);
    }

    [Fact]
    public async Task SetAsyncPollsReadBackUntilVerificationTimeoutWithoutRepeatingWrites()
    {
        // EC transitions on the 3rd post-write GetRawMode read.
        var controller = new StubNativeController(initialRawMode: 1, writeDelayReads: 2);
        using var backend = new PowerBatteryBackend(
            @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\1.0.13.102\PowerBattery.dll",
            controller,
            verificationPollInterval: TimeSpan.FromMilliseconds(5));

        ModeSetResult result = await backend.SetAsync(
            ChargingMode.Normal,
            new ModeWriteOptions(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(2)));

        Assert.True(result.WriteAttempted);
        Assert.True(result.ReadBackVerified);
        Assert.Equal(ChargingMode.Normal, result.ReadBackMode);
        Assert.Equal(1, controller.WriteCount);
        Assert.True(controller.ReadCount >= 4); // 1 pre-write + 3 post-write reads
    }

    [Fact]
    public async Task DisposeNeverUnloadsNativeControllerWhileReadIsInFlight()
    {
        var controller = new BlockingReadNativeController();
        var backend = new PowerBatteryBackend(
            @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\1.0.13.102\PowerBattery.dll",
            controller,
            controller,
            readTimeout: TimeSpan.FromSeconds(5));

        Task<ModeReadResult> readTask = backend.ReadAsync().AsTask();
        await controller.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Call Dispose concurrently while native GetRawMode is executing.
        Task disposeTask = Task.Run(backend.Dispose);
        await Task.Delay(30);
        Assert.False(controller.DisposedWhileInNativeCall);
        Assert.False(controller.IsDisposed);

        controller.AllowReadReturn.SetResult(1);
        ModeReadResult read = await readTask;
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(read.Verified);
        Assert.Equal(ChargingMode.Conservation, read.Mode);
        Assert.False(controller.DisposedWhileInNativeCall);
        Assert.True(controller.IsDisposed);
    }

    [Fact]
    public async Task ResilientBackendRetriesAfterIntervalAndUpgradesToLiveController()
    {
        var clock = new TestMonotonicClock();
        int attempts = 0;
        bool makeAvailable = false;

        using var resilient = new ResilientPowerBatteryBackend(
            backendFactory: () =>
            {
                attempts++;
                if (!makeAvailable)
                {
                    throw new FileNotFoundException("Lenovo Vantage update in progress");
                }

                return new PowerBatteryBackend(
                    @"C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin\1.0.13.102\PowerBattery.dll",
                    new StubNativeController(initialRawMode: 1, writeDelayReads: 0));
            },
            clock: clock,
            retryInterval: TimeSpan.FromSeconds(60));

        Assert.False(resilient.IsAvailable());
        Assert.Equal(1, attempts);

        // Within retry interval: throttled, no redundant discovery calls.
        makeAvailable = true;
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(resilient.IsAvailable());
        Assert.Equal(1, attempts);

        // After retry interval elapses: seamlessly discovers and upgrades!
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(resilient.IsAvailable());
        Assert.Equal(2, attempts);

        ModeReadResult read = await resilient.ReadAsync();
        Assert.True(read.Verified);
        Assert.Equal(ChargingMode.Conservation, read.Mode);
    }

    [Theory]
    [InlineData("CN=Lenovo, OU=G17, O=Lenovo, L=Morrisville, S=North Carolina, C=US", true)]
    [InlineData("CN=\"Lenovo (Beijing) Limited\", O=\"Lenovo (Beijing) Limited\", C=CN", true)]
    [InlineData("CN=Lenovo, O=Lenovo Group Limited", true)]
    [InlineData("CN=Contoso, O=Contoso Ltd", false)]
    [InlineData("CN=Lenovo, O=LenovoFake Corp", false)]
    [InlineData("Unavailable", false)]
    [InlineData("", false)]
    public void SignerValidationAcceptsOnlyTrustedLenovoOrganizationSubjects(string subject, bool expected)
    {
        Assert.Equal(expected, PowerBatteryInspector.IsTrustedLenovoSigner(subject));
    }

    [Fact]
    public void InspectionAcceptsFallbackSetterOnlyAndRejectsUntrustedSigner()
    {
        var fallbackExports = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [PowerBatteryExports.Constructor] = true,
            [PowerBatteryExports.Destructor] = true,
            [PowerBatteryExports.GetChargingMode] = true,
            [PowerBatteryExports.SetChargingMode] = false,
            [PowerBatteryExports.SetChargingModeFallback] = true,
        };

        var validFallback = new PowerBatteryInspection(
            @"C:\ProgramData\Lenovo\PowerBattery.dll",
            "1.0.13.102",
            "x64",
            "ABC",
            "CN=Lenovo, OU=G17, O=Lenovo, L=Morrisville, S=North Carolina, C=US",
            "Valid",
            fallbackExports,
            [],
            []);
        var untrustedSigner = validFallback with { Signer = "CN=Unknown, O=Example Corp" };

        Assert.True(validFallback.IsCompatible);
        Assert.False(untrustedSigner.IsCompatible);
    }

    [Theory]
    [InlineData("1.0.13.41", 1, 0, 13, 41)]
    [InlineData("1, 0, 13, 102", 1, 0, 13, 102)]
    [InlineData("1.0.13.102 (build 5)", 1, 0, 13, 102)]
    public void FileVersionParserHandlesDottedCommasAndMetadata(
        string raw,
        int major,
        int minor,
        int build,
        int revision)
    {
        Version? parsed = PowerBatteryInstallation.TryParseFileVersion(raw);
        Assert.Equal(new Version(major, minor, build, revision), parsed);
    }

    [Fact]
    public void PeReaderRejectsRvaFallingIntoUninitializedBssTail()
    {
        var sections = new[]
        {
            new PortableExecutableImageReader.Section(
                VirtualAddress: 0x1000,
                VirtualSize: 0x2000,
                RawSize: 0x0400,
                RawOffset: 0x0200),
        };

        // Inside raw data succeeds.
        Assert.Equal(0x0210, PortableExecutableImageReader.RvaToOffset(0x1010, sections, fileLength: 0x4000));

        // Inside BSS tail (past RawSize 0x400, inside VirtualSize 0x2000) MUST fail.
        Assert.Throws<InvalidDataException>(() =>
            PortableExecutableImageReader.RvaToOffset(0x1500, sections, fileLength: 0x4000));
    }

    private sealed class StubNativeController : ChargePilot.Lenovo.PowerBattery.IChargingModeController
    {
        private int currentRaw;
        private int pendingTarget;
        private int remainingReadsBeforeCommit;

        public StubNativeController(int initialRawMode, int writeDelayReads)
        {
            currentRaw = initialRawMode;
            pendingTarget = initialRawMode;
            WriteDelayReads = writeDelayReads;
        }

        public int WriteDelayReads { get; }
        public int ReadCount { get; private set; }
        public int WriteCount { get; private set; }

        public int GetRawMode()
        {
            ReadCount++;
            if (remainingReadsBeforeCommit > 0)
            {
                remainingReadsBeforeCommit--;
                if (remainingReadsBeforeCommit == 0)
                {
                    currentRaw = pendingTarget;
                }
            }

            return currentRaw;
        }

        public NativeSetterResult SetRawMode(int mode)
        {
            WriteCount++;
            pendingTarget = mode;
            if (WriteDelayReads <= 0)
            {
                currentRaw = mode;
            }
            else
            {
                remainingReadsBeforeCommit = WriteDelayReads + 1;
            }

            return new NativeSetterResult("stub", false, mode);
        }
    }

    private sealed class BlockingReadNativeController : ChargePilot.Lenovo.PowerBattery.IChargingModeController, IDisposable
    {
        private int inNativeCall;

        public TaskCompletionSource<bool> ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> AllowReadReturn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsDisposed { get; private set; }
        public bool DisposedWhileInNativeCall { get; private set; }

        public int GetRawMode()
        {
            Interlocked.Increment(ref inNativeCall);
            try
            {
                ReadEntered.TrySetResult(true);
                return AllowReadReturn.Task.GetAwaiter().GetResult();
            }
            finally
            {
                Interlocked.Decrement(ref inNativeCall);
            }
        }

        public NativeSetterResult SetRawMode(int mode) => new("stub", false, mode);

        public void Dispose()
        {
            if (Volatile.Read(ref inNativeCall) > 0)
            {
                DisposedWhileInNativeCall = true;
            }

            IsDisposed = true;
        }
    }

    private sealed class TestMonotonicClock : IClock
    {
        private long ticks;
        public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UtcNow;
        public long GetTimestamp() => ticks;
        public TimeSpan GetElapsedTime(long startingTimestamp) => TimeSpan.FromTicks(Math.Max(0L, ticks - startingTimestamp));
        public void Advance(TimeSpan delta)
        {
            UtcNow += delta;
            ticks += delta.Ticks;
        }
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
        {
            Advance(delay);
            return Task.CompletedTask;
        }
    }
}
