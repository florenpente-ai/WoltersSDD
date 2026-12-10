using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FiscalDataPlatform.Infrastructure;

internal static class AtomicFilePublication
{
    private const int FileExists = unchecked((int)0x80070050);
    private const int AlreadyExists = unchecked((int)0x800700b7);
    private const int UnixAlreadyExists = 17;

    // Both names are in the same private directory, and the staged file has been closed.
    internal static bool TryPublish(string staged, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                File.Move(staged, target, overwrite: false);
                return true;
            }
            catch (IOException exception) when (exception.HResult is FileExists or AlreadyExists)
            {
                return false;
            }
        }

        // link creates the final name atomically, and fails if that name already exists.
        // File.Move on Unix can check for absence before calling a replacing rename.
        var result = OperatingSystem.IsMacOS() ? LinkMacOS(staged, target) : LinkUnix(staged, target);
        if (result == 0)
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        return error == UnixAlreadyExists
            ? false
            : throw new IOException("Unable to publish the result atomically.", new Win32Exception(error));
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkUnix(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string staged, [MarshalAs(UnmanagedType.LPUTF8Str)] string target);

    [DllImport("libSystem.B.dylib", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkMacOS(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string staged, [MarshalAs(UnmanagedType.LPUTF8Str)] string target);
}
