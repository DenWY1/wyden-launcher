using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;

namespace Wyden.UI.Services;

public interface IPlatformDialogService
{
    Task<string?> PickFolderAsync(string title, string? suggestedStartPath = null);
    Task<string?> PickPngFileAsync(string title);
    Task<string?> PickImageFileAsync(string title);
    Task<string?> PickExecutableFileAsync(string title);
    Task<IReadOnlyList<string>> PickModJarFilesAsync(string title);
    Task<IReadOnlyList<string>> PickZipFilesAsync(string title);
    Task<IReadOnlyList<string>> PickAnyFilesAsync(string title);
    Task<string?> PickModpackArchiveAsync(string title);
    Task<string?> SaveModpackArchiveAsync(string title, string suggestedFileName, bool asMrpack);
    void OpenFolderInExplorer(string path);
    void RevealFileInExplorer(string filePath);
    void OpenUrlInBrowser(string url);
    Task CopyTextToClipboardAsync(string text);
    Task<bool> CopyImageToClipboardAsync(string imageFilePath);
}

public sealed class AvaloniaPlatformDialogService : IPlatformDialogService
{
    public async Task<string?> PickFolderAsync(string title, string? suggestedStartPath = null)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return null;
        }

        var storage = desktop.MainWindow.StorageProvider;
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(suggestedStartPath) && Directory.Exists(suggestedStartPath))
        {
            startFolder = await storage.TryGetFolderFromPathAsync(suggestedStartPath);
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = startFolder
        });

        return folders.Count > 0 ? folders[0].Path.LocalPath : null;
    }

    public async Task<string?> PickPngFileAsync(string title)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return null;
        }

        var storage = desktop.MainWindow.StorageProvider;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Minecraft Skin PNG")
                {
                    Patterns = ["*.png"],
                    MimeTypes = ["image/png"]
                }
            ]
        });

        return files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    public async Task<string?> PickImageFileAsync(string title)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return null;
        }

        var storage = desktop.MainWindow.StorageProvider;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Изображения (PNG, JPG, WEBP)")
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"],
                    MimeTypes = ["image/png", "image/jpeg", "image/webp"]
                }
            ]
        });

        return files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    public async Task<string?> PickExecutableFileAsync(string title)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return null;
        }

        var storage = desktop.MainWindow.StorageProvider;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Java Executable (javaw.exe, java.exe)")
                {
                    Patterns = ["javaw.exe", "java.exe", "*.exe"]
                }
            ]
        });

        return files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    public async Task<IReadOnlyList<string>> PickModJarFilesAsync(string title)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return [];
        }

        var storage = desktop.MainWindow.StorageProvider;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Minecraft Mods (*.jar)")
                {
                    Patterns = ["*.jar", "*.jar.disabled"]
                }
            ]
        });

        return files
            .Select(f => f.Path.LocalPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
    }

    public async Task<IReadOnlyList<string>> PickZipFilesAsync(string title)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return [];
        }

        var storage = desktop.MainWindow.StorageProvider;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Datapack Archives (*.zip)")
                {
                    Patterns = ["*.zip", "*.zip.disabled"]
                }
            ]
        });

        return files
            .Select(f => f.Path.LocalPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
    }

    public async Task<IReadOnlyList<string>> PickAnyFilesAsync(string title)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return [];
        }

        var storage = desktop.MainWindow.StorageProvider;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("All Files (*.*)")
                {
                    Patterns = ["*"]
                }
            ]
        });

        return files
            .Select(f => f.Path.LocalPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
    }

    public async Task<string?> PickModpackArchiveAsync(string title)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return null;
        }

        var storage = desktop.MainWindow.StorageProvider;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Архивы сборок (*.mrpack, *.zip)")
                {
                    Patterns = ["*.mrpack", "*.zip"]
                }
            ]
        });

        return files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    public async Task<string?> SaveModpackArchiveAsync(string title, string suggestedFileName, bool asMrpack)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return null;
        }

        var storage = desktop.MainWindow.StorageProvider;
        var ext = asMrpack ? "mrpack" : "zip";
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = ext,
            FileTypeChoices =
            [
                asMrpack
                    ? new FilePickerFileType("Modrinth Pack (*.mrpack)") { Patterns = ["*.mrpack"] }
                    : new FilePickerFileType("Архив сборки (*.zip)") { Patterns = ["*.zip"] }
            ]
        });

        return file?.Path.LocalPath;
    }

    public void OpenFolderInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
        {
            UseShellExecute = true
        });
    }

    public void RevealFileInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        if (File.Exists(filePath) || Directory.Exists(filePath))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"")
            {
                UseShellExecute = true
            });
            return;
        }

        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            OpenFolderInExplorer(dir);
    }

    public void OpenUrlInBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        Process.Start(new ProcessStartInfo(url)
        {
            UseShellExecute = true
        });
    }

    public async Task CopyTextToClipboardAsync(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow is null)
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(desktop.MainWindow)?.Clipboard;
        if (clipboard is not null)
            await clipboard.SetTextAsync(text);
    }

    public Task<bool> CopyImageToClipboardAsync(string imageFilePath)
    {
        if (string.IsNullOrWhiteSpace(imageFilePath) || !File.Exists(imageFilePath))
            return Task.FromResult(false);

        try
        {
            byte[]? dibBytes = null;
            byte[]? pngBytes = null;

            try
            {
                if (imageFilePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    pngBytes = File.ReadAllBytes(imageFilePath);

                using var srcBmp = new Bitmap(imageFilePath);
                var w = srcBmp.PixelSize.Width;
                var h = srcBmp.PixelSize.Height;
                if (w > 0 && h > 0)
                {
                    using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
                    using (var ctx = rtb.CreateDrawingContext())
                        ctx.DrawImage(srcBmp, new Rect(0, 0, w, h));

                    var stride = w * 4;
                    var rawBgra = new byte[stride * h];
                    var handle = GCHandle.Alloc(rawBgra, GCHandleType.Pinned);
                    try
                    {
                        rtb.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), rawBgra.Length, stride);
                    }
                    finally
                    {
                        handle.Free();
                    }

                    // Build standard 32-bit bottom-up BITMAPINFOHEADER + BGRA pixels for universal CF_DIB paste
                    dibBytes = new byte[40 + rawBgra.Length];
                    BitConverter.TryWriteBytes(dibBytes.AsSpan(0, 4), 40);             // biSize
                    BitConverter.TryWriteBytes(dibBytes.AsSpan(4, 4), w);              // biWidth
                    BitConverter.TryWriteBytes(dibBytes.AsSpan(8, 4), h);              // biHeight (bottom-up)
                    BitConverter.TryWriteBytes(dibBytes.AsSpan(12, 2), (ushort)1);     // biPlanes
                    BitConverter.TryWriteBytes(dibBytes.AsSpan(14, 2), (ushort)32);    // biBitCount
                    BitConverter.TryWriteBytes(dibBytes.AsSpan(16, 4), 0);             // BI_RGB
                    BitConverter.TryWriteBytes(dibBytes.AsSpan(20, 4), rawBgra.Length);// biSizeImage

                    for (var y = 0; y < h; y++)
                    {
                        var srcOffset = (h - 1 - y) * stride;
                        var dstOffset = 40 + y * stride;
                        Buffer.BlockCopy(rawBgra, srcOffset, dibBytes, dstOffset, stride);
                    }
                }
            }
            catch
            {
                // Fall back to CF_HDROP if pixel decode fails
            }

            // Build CF_HDROP (DROPFILES 20-byte header + UTF-16 path + double null)
            var fullPath = Path.GetFullPath(imageFilePath);
            var pathBytes = Encoding.Unicode.GetBytes(fullPath + "\0\0");
            var hdropBytes = new byte[20 + pathBytes.Length];
            BitConverter.TryWriteBytes(hdropBytes.AsSpan(0, 4), 20); // pFiles offset
            BitConverter.TryWriteBytes(hdropBytes.AsSpan(16, 4), 1); // fWide = TRUE
            Buffer.BlockCopy(pathBytes, 0, hdropBytes, 20, pathBytes.Length);

            var ok = TryWriteWin32Clipboard(dibBytes, pngBytes, hdropBytes);
            return Task.FromResult(ok);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    private const uint CfDib = 8;
    private const uint CfHDrop = 15;
    private const uint GmemMoveable = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint hMem);

    private static bool TryWriteWin32Clipboard(byte[]? dibBytes, byte[]? pngBytes, byte[] hdropBytes)
    {
        var opened = false;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(0))
            {
                opened = true;
                break;
            }
            Thread.Sleep(20);
        }

        if (!opened)
            return false;

        try
        {
            EmptyClipboard();
            var anySet = false;

            if (dibBytes is { Length: > 0 } && TrySetFormat(CfDib, dibBytes))
                anySet = true;

            if (pngBytes is { Length: > 0 })
            {
                var cfPng = RegisterClipboardFormatW("PNG");
                if (cfPng != 0 && TrySetFormat(cfPng, pngBytes))
                    anySet = true;
            }

            if (TrySetFormat(CfHDrop, hdropBytes))
                anySet = true;

            return anySet;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool TrySetFormat(uint format, byte[] data)
    {
        var hGlobal = GlobalAlloc(GmemMoveable, (nuint)data.Length);
        if (hGlobal == 0)
            return false;

        var ptr = GlobalLock(hGlobal);
        if (ptr == 0)
        {
            GlobalFree(hGlobal);
            return false;
        }

        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        if (SetClipboardData(format, hGlobal) == 0)
        {
            GlobalFree(hGlobal);
            return false;
        }

        return true;
    }
}
