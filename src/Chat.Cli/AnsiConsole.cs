using System.Runtime.InteropServices;

namespace Chat.Cli;

/// <summary>Best-effort VT100 enablement for console redraws.</summary>
internal static class AnsiConsole
{
    public static bool TryEnable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            var handle = GetStdHandle(-11);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                return false;
            }
            if (!GetConsoleMode(handle, out var mode))
            {
                return false;
            }
            return SetConsoleMode(handle, mode | 0x0004);
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr handle, uint mode);
}
