using System.Runtime.InteropServices;

namespace Wyden.Infrastructure.Mods;

/// <summary>
/// Нативное перемещение файлов в Корзину Windows через Win32 Shell API (SHFileOperationW).
/// </summary>
internal static class WindowsRecycleBin
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW fileOp);

    public static bool TryMoveToRecycleBin(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        var isFile = File.Exists(fullPath);
        var isDir = Directory.Exists(fullPath);
        if (!isFile && !isDir)
            return false;

        var normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = normalized + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
        };

        var result = SHFileOperationW(ref op);
        return result == 0 && !op.fAnyOperationsAborted && !File.Exists(normalized) && !Directory.Exists(normalized);
    }
}
