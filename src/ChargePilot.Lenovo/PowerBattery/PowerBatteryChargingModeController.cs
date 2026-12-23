using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ChargePilot.Lenovo.PowerBattery;

#pragma warning disable CS0169
[NativeCppClass]
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct CChargingMode
{
    private long value;
}
#pragma warning restore CS0169

internal sealed record NativeSetterResult(string Setter, bool UsedFallback, int NativeReturnCode);

internal interface IChargingModeController
{
    int GetRawMode();

    NativeSetterResult SetRawMode(int mode);
}

internal sealed class NativeChargingModeBufferHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    // Allocate a generously sized pinned unmanaged buffer (256 bytes, zeroed)
    // so GC never relocates the C++ CChargingMode object and any future Lenovo
    // Vantage minor layout expansion past 16 bytes cannot corrupt the .NET heap.
    public const int BufferSizeBytes = 256;

    private NativeChargingModeBufferHandle(IntPtr pointer)
        : base(ownsHandle: true)
    {
        SetHandle(pointer);
    }

    public static NativeChargingModeBufferHandle AllocateZeroed()
    {
        IntPtr pointer = Marshal.AllocHGlobal(BufferSizeBytes);
        try
        {
            byte[] zeros = new byte[BufferSizeBytes];
            Marshal.Copy(zeros, 0, pointer, BufferSizeBytes);
            return new NativeChargingModeBufferHandle(pointer);
        }
        catch
        {
            Marshal.FreeHGlobal(pointer);
            throw;
        }
    }

    protected override bool ReleaseHandle()
    {
        Marshal.FreeHGlobal(handle);
        return true;
    }
}

internal sealed class PowerBatteryChargingModeController : IChargingModeController, IDisposable
{
    private readonly PowerBatteryLibrary library;
    private readonly NativeChargingModeBufferHandle instanceBuffer;
    private readonly ConstructorDelegate constructor;
    private readonly DestructorDelegate destructor;
    private readonly GetChargingModeDelegate getChargingMode;
    private readonly SetChargingModeDelegate? setChargingMode;
    private readonly SetChargingModeFallbackDelegate? setChargingModeFallback;
    private bool constructed;
    private int disposed;

    private PowerBatteryChargingModeController(PowerBatteryLibrary library)
    {
        this.library = library;
        constructor = library.GetRequiredDelegate<ConstructorDelegate>(PowerBatteryExports.Constructor);
        destructor = library.GetRequiredDelegate<DestructorDelegate>(PowerBatteryExports.Destructor);
        getChargingMode = library.GetRequiredDelegate<GetChargingModeDelegate>(PowerBatteryExports.GetChargingMode);
        setChargingMode = library.TryGetDelegate<SetChargingModeDelegate>(PowerBatteryExports.SetChargingMode);
        setChargingModeFallback = library.TryGetDelegate<SetChargingModeFallbackDelegate>(PowerBatteryExports.SetChargingModeFallback);

        if (setChargingMode is null && setChargingModeFallback is null)
        {
            throw new EntryPointNotFoundException("Neither supported PowerBattery SetChargingMode export is available.");
        }

        instanceBuffer = NativeChargingModeBufferHandle.AllocateZeroed();
        try
        {
            _ = constructor(instanceBuffer.DangerousGetHandle());
            constructed = true;
        }
        catch
        {
            instanceBuffer.Dispose();
            throw;
        }
    }

    public static PowerBatteryChargingModeController Open(string absolutePath)
    {
        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("PowerBattery.dll requires an x64 process.");
        }

        string path = Path.GetFullPath(absolutePath);
        PowerBatteryInspection inspection = PowerBatteryInspector.Inspect(path);
        return Open(inspection);
    }

    internal static PowerBatteryChargingModeController Open(PowerBatteryInspection inspection)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("PowerBattery.dll requires an x64 process.");
        }

        if (!inspection.IsCompatible)
        {
            throw new InvalidOperationException("PowerBattery.dll did not pass the x64, Lenovo signature, and export inspection.");
        }

        PowerBatteryLibrary library = PowerBatteryLibrary.OpenVerified(inspection.AbsolutePath);
        try
        {
            return new PowerBatteryChargingModeController(library);
        }
        catch
        {
            library.Dispose();
            throw;
        }
    }

    public int GetRawMode()
    {
        ThrowIfDisposed();
        return getChargingMode(instanceBuffer.DangerousGetHandle());
    }

    public NativeSetterResult SetRawMode(int mode)
    {
        ThrowIfDisposed();

        if (setChargingMode is not null)
        {
            return new NativeSetterResult(
                PowerBatteryExports.SetChargingMode,
                UsedFallback: false,
                setChargingMode(instanceBuffer.DangerousGetHandle(), mode));
        }

        // The fallback is selected only because the primary export was absent.
        // One request maps to one native write; it is never retried via the other setter.
        return new NativeSetterResult(
            PowerBatteryExports.SetChargingModeFallback,
            UsedFallback: true,
            setChargingModeFallback!(instanceBuffer.DangerousGetHandle(), mode, false));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (constructed && !instanceBuffer.IsInvalid && !instanceBuffer.IsClosed)
            {
                destructor(instanceBuffer.DangerousGetHandle());
            }
        }
        finally
        {
            constructed = false;
            instanceBuffer.Dispose();
            library.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr ConstructorDelegate(IntPtr instance);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void DestructorDelegate(IntPtr instance);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int GetChargingModeDelegate(IntPtr instance);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int SetChargingModeDelegate(IntPtr instance, int mode);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int SetChargingModeFallbackDelegate(
        IntPtr instance,
        int mode,
        [MarshalAs(UnmanagedType.I1)] bool useCompatibilityMode);
}

internal sealed class PowerBatteryLibrary : IDisposable
{
    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    private IntPtr module;
    private int disposed;

    private PowerBatteryLibrary(IntPtr module)
    {
        this.module = module;
    }

    public static PowerBatteryLibrary Open(string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("PowerBattery.dll must be loaded with an absolute path.", nameof(path));
        }

        string absolutePath = Path.GetFullPath(path);
        PortableExecutableImage image = PortableExecutableImageReader.Read(absolutePath);
        if (image.Architecture != "x64")
        {
            throw new BadImageFormatException($"Expected an x64 PowerBattery.dll, found {image.Architecture}.");
        }

        return OpenVerified(absolutePath);
    }

    internal static PowerBatteryLibrary OpenVerified(string absolutePath)
    {
        if (!Path.IsPathFullyQualified(absolutePath))
        {
            throw new ArgumentException("PowerBattery.dll must be loaded with an absolute path.", nameof(absolutePath));
        }

        IntPtr loaded = LoadLibraryExW(
            absolutePath,
            IntPtr.Zero,
            LoadLibrarySearchDllLoadDir | LoadLibrarySearchSystem32);
        if (loaded == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not load {absolutePath}.");
        }

        return new PowerBatteryLibrary(loaded);
    }

    public T GetRequiredDelegate<T>(string exportName)
        where T : Delegate
    {
        T? method = TryGetDelegate<T>(exportName);
        return method ?? throw new EntryPointNotFoundException($"Required export was not found: {exportName}");
    }

    public T? TryGetDelegate<T>(string exportName)
        where T : Delegate
    {
        ThrowIfDisposed();
        IntPtr address = GetProcAddress(module, exportName);
        return address == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        IntPtr handle = Interlocked.Exchange(ref module, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            // Never throw from Dispose(); releasing a module during shutdown
            // cleanup must not mask primary errors or abort remaining disposals.
            _ = FreeLibrary(handle);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string fileName, IntPtr file, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procedureName);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);
}
