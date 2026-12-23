using System.Runtime.InteropServices;

namespace ChargePilot.Engine;

internal static class ConsoleAttachment
{
    private const uint AttachParentProcess = 0xFFFFFFFF;

    public static void TryAttachToParent()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Never attach to a parent console when standard output or error is
        // already redirected (for example, PowerShell piping/capturing JSON),
        // because AttachConsole can detach or hide redirected handles in WinExe.
        if (Console.IsOutputRedirected || Console.IsErrorRedirected)
        {
            return;
        }

        _ = AttachConsole(AttachParentProcess);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);
}
