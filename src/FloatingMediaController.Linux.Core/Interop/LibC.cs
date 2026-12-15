using System.Runtime.InteropServices;

namespace FloatingMediaController.Interop;

internal static unsafe partial class LibC
{
    private const int AtFdCwd = -100;
    private const uint StatxType = 0x1, StatxSize = 0x200;
    private const ushort TypeMask = 0xF000, RegularFile = 0x8000;

    // struct statx has the same layout on every architecture (unlike struct stat): 256 bytes,
    // stx_mode (u16) at offset 28, stx_size (u64) at offset 40.
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(int dirfd, string path, int flags, uint mask, byte* buffer);

    /// <summary>
    /// True for a regular file (following symlinks). .NET reports FIFOs and devices as ordinary files, and
    /// reading one could block forever (a FIFO) or never end (/dev/zero).
    /// </summary>
    public static bool IsRegularFile(string path, out long size)
    {
        size = 0;
        var buffer = stackalloc byte[256];
        try
        {
            if (statx(AtFdCwd, path, 0, StatxType | StatxSize, buffer) != 0)
                return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false; // glibc older than 2.28: no local artwork rather than a risk
        }

        var mode = *(ushort*)(buffer + 28);
        size = *(long*)(buffer + 40);
        return (mode & TypeMask) == RegularFile;
    }
}
