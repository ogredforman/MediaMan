using System.Runtime.InteropServices;

namespace MediaMan.Server.Downloads;

/// <summary>
/// Hardlinks a file (SPEC §7.7 step 3); .NET has no API for it. Windows uses <c>CreateHardLinkW</c>, Linux and macOS
/// use libc <c>link</c>. Any failure (another volume, a file system without hardlinks, no libc) returns false, and the
/// caller falls back to moving the file once seeding ends.
/// </summary>
internal static partial class HardLink
{
    public static bool TryCreate(string source, string destination)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? CreateHardLinkW(destination, source, IntPtr.Zero)
                : Link(source, destination) == 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);

    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string oldPath, string newPath);
}
