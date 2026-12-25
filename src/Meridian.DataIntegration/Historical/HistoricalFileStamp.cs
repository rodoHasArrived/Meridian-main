using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meridian.DataIntegration.Historical;

/// <summary>
/// What the file system says about one version of a file. Length and last-write time alone do not notice
/// a same-length replacement whose last-write time was put back. The change time does: the system sets it
/// on every write, rename and time change, and the usual tools cannot set it. This is still not proof of
/// content. Someone who can write to the raw disk, or move the system clock back, can defeat it.
/// </summary>
internal readonly record struct HistoricalFileStamp(
    long Length, DateTime LastWriteUtc, DateTime ChangedUtc, ulong FileId, ulong Volume)
{
    public DateTime LatestUtc => LastWriteUtc > ChangedUtc ? LastWriteUtc : ChangedUtc;

    /// <returns>
    /// <see langword="null"/> when the file is missing or this system reports no change time (macOS, some
    /// network and FAT volumes). Such a file has no stamp to trust.
    /// </returns>
    public static HistoricalFileStamp? TryRead(string path)
    {
        try
        {
            return OperatingSystem.IsLinux() ? TryReadLinux(path)
                : OperatingSystem.IsWindows() ? TryReadWindows(path)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException
            or EntryPointNotFoundException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static HistoricalFileStamp? TryReadLinux(string path)
    {
        const int currentDirectory = -100;
        const int noFollowAndAskServer = 0x100 | 0x2000;
        const uint wanted = 0x40 | 0x80 | 0x100 | 0x200; // Last write, change, inode, size.
        return NativeMethods.statx(currentDirectory, path, noFollowAndAskServer, wanted, out var found) == 0 && (found.Mask & wanted) == wanted
            ? new HistoricalFileStamp((long)found.Size, found.LastWrite.ToUtc(), found.Changed.ToUtc(), found.Inode,
                ((ulong)found.DeviceMajor << 32) | found.DeviceMinor)
            : null;
    }

    private static HistoricalFileStamp? TryReadWindows(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!NativeMethods.GetFileInformationByHandleEx(file, 0, out BasicInfo times, Marshal.SizeOf<BasicInfo>()) || times.Changed <= 0 ||
            !NativeMethods.GetFileInformationByHandleEx(file, 18, out FileIdInfo id, Marshal.SizeOf<FileIdInfo>()))
            return null;
        return new HistoricalFileStamp(RandomAccess.GetLength(file), DateTime.FromFileTimeUtc(times.LastWrite),
            DateTime.FromFileTimeUtc(times.Changed), id.Low ^ id.High, id.Volume);
    }

    /// <summary>struct statx. The kernel defines one layout for every processor.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(96)] public StatxTime Changed;
        [FieldOffset(112)] public StatxTime LastWrite;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StatxTime
    {
        public long Seconds;
        public uint Nanoseconds;
        public int Reserved;

        public readonly DateTime ToUtc() => DateTime.UnixEpoch.AddTicks(Seconds * TimeSpan.TicksPerSecond + Nanoseconds / 100);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Created;
        public long LastAccess;
        public long LastWrite;
        public long Changed;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    private static class NativeMethods
    {
        [DllImport("libc", EntryPoint = "statx", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        internal static extern int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out Statx found);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo found, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out FileIdInfo found, int size);
    }
}
