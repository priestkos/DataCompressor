using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DataCompressor.Logic;

/// <summary>The few Windows calls the folder checks need: a folder's real path (links and short names resolved), its
/// identity (volume serial and file index, the same through a share or a mapped drive) and its free space.</summary>
internal static class NativePath
{
    private const uint ReadAttributes = 0x80;
    private const uint ShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x0200_0000; // needed to open a folder

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInfo
    {
        public uint Attributes;
        public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint VolumeSerial;
        public uint SizeHigh, SizeLow;
        public uint Links;
        public uint IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] buffer, uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeToCaller, out ulong total, out ulong totalFree);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, byte[] info, int size);

    private static string LongPath(string path)
    {
        var full = StripLongPrefix(Path.GetFullPath(path));
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private static IOException LastError(string what)
    {
        var error = Marshal.GetLastWin32Error();
        return new IOException($"{what}: {new System.ComponentModel.Win32Exception(error).Message}", unchecked((int)0x8007_0000 | error));
    }

    /// <summary>Opens a file so that it can be read and moved through the handle while nobody else can write to it,
    /// delete it, or rename another file over it. Fails while another program has it open for writing.</summary>
    public static SafeFileHandle OpenToMove(string path)
    {
        const uint genericRead = 0x8000_0000, delete = 0x0001_0000, shareRead = 0x1;
        var handle = CreateFileW(LongPath(path), genericRead | delete, shareRead, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;
        var ex = LastError(Path.GetFileName(path));
        handle.Dispose();
        throw ex;
    }

    /// <summary>Renames the open file. Throws, and never overwrites, when <paramref name="to"/> exists.</summary>
    public static void Rename(SafeFileHandle handle, string to)
    {
        // FILE_RENAME_INFO on 64-bit: flags (4) + padding (4), root directory (8), name length in bytes (4), name.
        var name = System.Text.Encoding.Unicode.GetBytes(LongPath(to));
        var info = new byte[20 + name.Length + 2];
        BitConverter.GetBytes(name.Length).CopyTo(info, 16);
        name.CopyTo(info, 20);
        if (!SetFileInformationByHandle(handle, 3, info, info.Length))
            throw LastError($"rename to {Path.GetFileName(to)}");
    }

    /// <summary>Marks the open file for deletion when its handle closes; best effort.</summary>
    public static void DeleteOnClose(SafeFileHandle handle) => SetFileInformationByHandle(handle, 4, [1], 1);

    /// <summary>"\\?\C:\x" becomes "C:\x" and "\\?\UNC\server\share" becomes "\\server\share".</summary>
    public static string StripLongPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    private static SafeFileHandle? Open(string path)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var handle = CreateFileW(path, ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;
        handle.Dispose();
        return null;
    }

    /// <summary>The real path of an existing file or folder (links followed, short names expanded), or null.</summary>
    public static string? FinalPath(string path)
    {
        using var handle = Open(path);
        if (handle is null)
            return null;
        var buffer = new char[1024];
        var n = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (n >= buffer.Length)
        {
            buffer = new char[n + 1];
            n = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        }

        return n == 0 || n >= buffer.Length ? null : StripLongPrefix(new string(buffer, 0, (int)n));
    }

    /// <summary>Volume serial and file index of an existing file or folder, or null.</summary>
    public static (uint Volume, ulong Index)? Identity(string path)
    {
        using var handle = Open(path);
        if (handle is null || !GetFileInformationByHandle(handle, out var info))
            return null;
        return (info.VolumeSerial, ((ulong)info.IndexHigh << 32) | info.IndexLow);
    }

    /// <summary>Free bytes available to this user on the volume that really holds <paramref name="directory"/> (an
    /// existing folder; UNC paths, mount points and junctions to other drives are measured where they lead).</summary>
    public static long? FreeBytes(string directory, out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "only available on Windows";
            return null;
        }

        var dir = directory.EndsWith('\\') ? directory : directory + "\\";
        if (GetDiskFreeSpaceExW(dir, out var free, out _, out _))
            return free > long.MaxValue ? long.MaxValue : (long)free;
        error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
        return null;
    }
}
