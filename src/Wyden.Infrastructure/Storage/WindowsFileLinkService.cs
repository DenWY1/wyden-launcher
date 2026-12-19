using System.Runtime.InteropServices;
using Wyden.Core.Interfaces;

namespace Wyden.Infrastructure.Storage;

/// <summary>
/// Подключение файлов из общего content-addressed пула в папку сборки через NTFS Hardlink
/// (работает на Windows без прав администратора) с автоматическим fallback на File.Copy при разных томах/ФС.
/// </summary>
public sealed class WindowsFileLinkService : IFileLinkService
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes);

    public bool LinkOrCopy(string sourcePoolPath, string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePoolPath) || !File.Exists(sourcePoolPath))
            throw new FileNotFoundException("Исходный файл в пуле ассетов не найден.", sourcePoolPath);

        var fullSource = Path.GetFullPath(sourcePoolPath);
        var fullDest = Path.GetFullPath(destinationPath);

        if (string.Equals(fullSource, fullDest, StringComparison.OrdinalIgnoreCase))
            return true;

        var destDir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrWhiteSpace(destDir))
            Directory.CreateDirectory(destDir);

        // Remove existing target cleanly so CreateHardLinkW can create the link atomically
        if (File.Exists(fullDest))
            File.Delete(fullDest);

        // Attempt NTFS hardlink (requires zero admin privileges on same NTFS volume)
        if (CreateHardLinkW(fullDest, fullSource, IntPtr.Zero))
            return true;

        // Cross-volume / FAT32 / exFAT fallback -> standard copy (never symlink)
        File.Copy(fullSource, fullDest, overwrite: true);
        return false;
    }
}
