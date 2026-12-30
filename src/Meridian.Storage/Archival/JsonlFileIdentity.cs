using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meridian.Storage.Archival;

/// <summary>
/// Recognizes a still-open file after an atomic path replacement. When the
/// platform cannot establish identity, writers compare outstanding bytes
/// and recovery reads its evidence again.
/// </summary>
internal readonly partial record struct JsonlFileIdentity(ulong Device, ulong Low, ulong High)
{
    public static JsonlFileIdentity? Read(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            // FILE_ID_INFO contains a volume serial and the 128-bit file identifier.
            const int fileIdInfo = 18;
            if (GetFileInformationByHandleEx(handle, fileIdInfo, out var id, 24) != 0)
                return new(id.Volume, id.Low, id.High);
        }
        else if (OperatingSystem.IsLinux())
        {
            const int atEmptyPath = 0x1000;
            const uint statxIno = 0x100;
            try
            {
                if (Statx(handle, "", atEmptyPath, statxIno, out var stat) == 0 && (stat.Mask & statxIno) != 0)
                    return new(((ulong)stat.Major << 32) | stat.Minor, stat.Inode, 0);
            }
            catch (EntryPointNotFoundException)
            {
                // Older libc. Use the same safe fallback as other platforms.
            }
        }
        return null;
    }

    // statx has a fixed Linux UAPI layout, unlike the platform-specific struct stat.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxBuffer
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(SafeFileHandle fd, string path, int flags, uint mask, out StatxBuffer buffer);

    [LibraryImport("kernel32.dll")]
    private static partial int GetFileInformationByHandleEx(
        SafeFileHandle handle, int infoClass, out FileIdInfo id, uint size);
}
