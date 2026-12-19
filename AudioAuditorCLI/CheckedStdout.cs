using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AudioQualityChecker.CLI;

internal static class CheckedStdout
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int standardHandle);

    internal static TextWriter Open()
    {
        // Console.Out suppresses broken-pipe errors on Windows. FileStream reports them so
        // machine-readable commands can cancel their workers and return an output error.
        IntPtr descriptor = OperatingSystem.IsWindows() ? GetStdHandle(-11) : new IntPtr(1);
        return Open(new SafeFileHandle(descriptor, ownsHandle: false));
    }

    internal static TextWriter Open(SafeFileHandle handle)
    {
        Stream stream;
        try
        {
            // Git Bash, MSYS2 and Cygwin pass an overlapped pipe; FileStream refuses a handle whose
            // async mode differs from the flag it is given, so take the mode from the handle itself.
            stream = new FileStream(handle, FileAccess.Write, 4096, handle.IsAsync);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            // A handle that cannot be wrapped still gets the output; only broken-pipe reporting is lost.
            stream = Console.OpenStandardOutput();
        }
        return new StreamWriter(stream, new UTF8Encoding(false), 65536) { AutoFlush = true };
    }
}
