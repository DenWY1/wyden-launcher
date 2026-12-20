using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wyden.Infrastructure.Mods;

/// <summary>
/// Нативное перемещение файлов и папок в Корзину Windows.
/// Выполняется в выделенном STA-потоке через современный COM IFileOperation
/// с резервным переходом на SHFileOperationW с явным двойным нуль-терминатором.
/// </summary>
public static class WindowsRecycleBin
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    // IFileOperation flags (Windows 8+ / 10 / 11)
    private const uint FOFX_NOSKIPJUNCTIONS = 0x00010000;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint FOFX_ADDUNDORECORD = 0x20000000;

    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    public readonly record struct RecycleResult(bool Success, int ErrorCode, string? Details);

    public static bool TryMoveToRecycleBin(string fullPath) =>
        MoveToRecycleBin(fullPath).Success;

    public static RecycleResult MoveToRecycleBin(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return new RecycleResult(false, -1, "Empty path.");

        var normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!File.Exists(normalized) && !Directory.Exists(normalized))
            return new RecycleResult(true, 0, null);

        RecycleResult lastResult = new(false, -1, null);
        int[] retryDelaysMs = [0, 180, 420];
        var triedOrphanCleanup = false;

        for (var attempt = 0; attempt < retryDelaysMs.Length; attempt++)
        {
            if (retryDelaysMs[attempt] > 0)
            {
                Thread.Sleep(retryDelaysMs[attempt]);
                ClearReadOnlyAttributesSafe(normalized);
            }

            lastResult = RunOnStaThread(() => MoveInternalOnSta(normalized));
            if (lastResult.Success)
                return lastResult;

            if (!File.Exists(normalized) && !Directory.Exists(normalized))
                return new RecycleResult(true, 0, null);

            // Some Minecraft mods (e.g. LyricsPlus gsmtc_bridge.ps1) leave orphaned background script processes
            // whose working directory / script path points inside the instance folder, causing ERROR_SHARING_VIOLATION (0x20).
            if (!triedOrphanCleanup && Directory.Exists(normalized))
            {
                triedOrphanCleanup = true;
                if (TryTerminateOrphanedFolderScripts(normalized) > 0)
                {
                    Thread.Sleep(250);
                    lastResult = RunOnStaThread(() => MoveInternalOnSta(normalized));
                    if (lastResult.Success || (!File.Exists(normalized) && !Directory.Exists(normalized)))
                        return new RecycleResult(true, 0, null);
                }
            }
        }

        return lastResult;
    }

    private static int TryTerminateOrphanedFolderScripts(string directoryPath)
    {
        try
        {
            var selfPid = Environment.ProcessId;
            var escapedDir = directoryPath.Replace("'", "''");
            var script =
                $"$target = '{escapedDir}'; " +
                $"$self = {selfPid}; " +
                "Get-CimInstance Win32_Process | Where-Object { " +
                "$_.ProcessId -ne $self -and " +
                "($_.Name -eq 'powershell.exe' -or $_.Name -eq 'pwsh.exe' -or $_.Name -eq 'cmd.exe') -and " +
                "$_.CommandLine -and $_.CommandLine.IndexOf($target, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 " +
                "} | Select-Object -ExpandProperty ProcessId";

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(script);

            using var proc = Process.Start(psi);
            if (proc is null)
                return 0;

            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3500))
            {
                try { proc.Kill(); } catch { /* ignore */ }
                return 0;
            }

            var killed = 0;
            foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(line.Trim(), out var pid) || pid <= 0 || pid == selfPid)
                    continue;
                try
                {
                    using var orphan = Process.GetProcessById(pid);
                    orphan.Kill(entireProcessTree: true);
                    orphan.WaitForExit(1000);
                    killed++;
                }
                catch
                {
                    // Process already exited or inaccessible
                }
            }

            return killed;
        }
        catch
        {
            return 0;
        }
    }

    private static RecycleResult RunOnStaThread(Func<RecycleResult> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return action();

        RecycleResult result = new(false, -1, "STA thread did not complete.");
        Exception? captured = null;

        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true,
            Name = "Wyden-RecycleBin-STA"
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
            return new RecycleResult(false, captured.HResult, captured.Message);

        return result;
    }

    private static RecycleResult MoveInternalOnSta(string normalizedPath)
    {
        var comResult = TryMoveViaIFileOperation(normalizedPath);
        if (comResult.Success)
            return comResult;

        var shResult = TryMoveViaSHFileOperation(normalizedPath);
        if (shResult.Success)
            return shResult;

        return new RecycleResult(
            false,
            comResult.ErrorCode != 0 ? comResult.ErrorCode : shResult.ErrorCode,
            $"IFileOperation=0x{comResult.ErrorCode:X8} ({comResult.Details}); SHFileOperation=0x{shResult.ErrorCode:X}");
    }

    private static RecycleResult TryMoveViaIFileOperation(string normalizedPath)
    {
        IFileOperation? fileOp = null;
        IShellItem? shellItem = null;

        try
        {
            var comType = Type.GetTypeFromCLSID(ClsidFileOperation);
            if (comType is null)
                return new RecycleResult(false, unchecked((int)0x80040154), "CLSID_FileOperation unavailable");

            fileOp = Activator.CreateInstance(comType) as IFileOperation;
            if (fileOp is null)
                return new RecycleResult(false, unchecked((int)0x80004002), "IFileOperation cast failed");

            var flags = FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_ALLOWUNDO
                        | FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD | FOFX_NOSKIPJUNCTIONS;
            var hr = fileOp.SetOperationFlags(flags);
            if (hr < 0)
                return new RecycleResult(false, hr, "SetOperationFlags failed");

            var iid = IidIShellItem;
            hr = SHCreateItemFromParsingName(normalizedPath, IntPtr.Zero, ref iid, out shellItem);
            if (hr < 0 || shellItem is null)
                return new RecycleResult(false, hr, "SHCreateItemFromParsingName failed");

            hr = fileOp.DeleteItem(shellItem, IntPtr.Zero);
            if (hr < 0)
                return new RecycleResult(false, hr, "DeleteItem failed");

            hr = fileOp.PerformOperations();
            if (hr < 0)
                return new RecycleResult(false, hr, "PerformOperations failed");

            _ = fileOp.GetAnyOperationsAborted(out var aborted);
            var gone = !File.Exists(normalizedPath) && !Directory.Exists(normalizedPath);
            if (!aborted && gone)
                return new RecycleResult(true, 0, null);

            return new RecycleResult(false, hr, aborted ? "Operation aborted" : "Path still exists after PerformOperations");
        }
        catch (COMException ex)
        {
            return new RecycleResult(false, ex.HResult, ex.Message);
        }
        catch (Exception ex)
        {
            return new RecycleResult(false, ex.HResult, ex.Message);
        }
        finally
        {
            if (shellItem is not null) Marshal.ReleaseComObject(shellItem);
            if (fileOp is not null) Marshal.ReleaseComObject(fileOp);
        }
    }

    private static RecycleResult TryMoveViaSHFileOperation(string normalizedPath)
    {
        // Allocate an explicit double-null-terminated UTF-16 buffer (PCZZWSTR) so .NET string marshaling cannot truncate the second NUL.
        var chars = new char[normalizedPath.Length + 2];
        normalizedPath.CopyTo(0, chars, 0, normalizedPath.Length);
        chars[^2] = '\0';
        chars[^1] = '\0';

        var pFrom = Marshal.AllocHGlobal(chars.Length * sizeof(char));
        try
        {
            Marshal.Copy(chars, 0, pFrom, chars.Length);
            var op = new SHFILEOPSTRUCTW
            {
                wFunc = FO_DELETE,
                pFrom = pFrom,
                pTo = IntPtr.Zero,
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
            };

            var rc = SHFileOperationW(ref op);
            var gone = !File.Exists(normalizedPath) && !Directory.Exists(normalizedPath);
            if (rc == 0 && !op.fAnyOperationsAborted && gone)
                return new RecycleResult(true, 0, null);

            return new RecycleResult(false, rc, op.fAnyOperationsAborted ? "Aborted" : $"rc={rc}");
        }
        finally
        {
            Marshal.FreeHGlobal(pFrom);
        }
    }

    private static void ClearReadOnlyAttributesSafe(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var attr = File.GetAttributes(path);
                if ((attr & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
                return;
            }

            if (!Directory.Exists(path))
                return;

            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attr = File.GetAttributes(f);
                    if ((attr & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(f, attr & ~FileAttributes.ReadOnly);
                }
                catch
                {
                    // Best effort
                }
            }
        }
        catch
        {
            // Best effort
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW fileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [In] ref Guid riid,
        out IShellItem ppv);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
    }

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IntPtr pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog(IntPtr popd);
        [PreserveSig] int SetProperties(IntPtr pproparray);
        [PreserveSig] int SetOwnerWindow(IntPtr hwndParent);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        [PreserveSig] int RenameItems([MarshalAs(UnmanagedType.IUnknown)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        [PreserveSig] int MoveItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszCopyName, IntPtr pfopsItem);
        [PreserveSig] int CopyItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
        [PreserveSig] int DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, IntPtr pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }
}
