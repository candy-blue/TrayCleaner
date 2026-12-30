using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TrayCleaner.Services;

public sealed class AttachResult
{
    public bool Success { get; init; }
    public string MethodUsed { get; init; } = string.Empty;
    public string Diagnostic { get; init; } = string.Empty;
    public bool HasZoneIdentifier { get; init; }
}

public enum AttachMode
{
    Auto,
    CallWndProc,
    GetMessage,
    RemoteThread
}

public sealed class HookInjector
{
    private const int WH_GETMESSAGE = 3;
    private const int WH_CALLWNDPROC = 4;
    private const uint WM_NULL = 0x0000;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    private const uint PROCESS_CREATE_THREAD = 0x0002;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x04;
    private const uint INFINITE = 0xFFFFFFFF;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, IntPtr lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, nuint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, nuint dwStackSize, IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out uint lpThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly PipeClient _pipe;

    public AttachResult LastAttachResult { get; private set; } = new();

    public HookInjector(PipeClient pipe)
    {
        _pipe = pipe;
    }

    public static string ResolveDllPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var beside = Path.Combine(baseDir, "TrayHook.dll");
        if (File.Exists(beside)) return beside;

        var probe = Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\TrayHook\x64\Release\TrayHook.dll"));
        if (File.Exists(probe)) return probe;

        var probeDebug = Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\TrayHook\x64\Debug\TrayHook.dll"));
        if (File.Exists(probeDebug)) return probeDebug;

        return beside;
    }

    public static uint GetExplorerPid()
    {
        var hTray = FindWindowW("Shell_TrayWnd", null);
        if (hTray == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(hTray, out var pid);
        return pid;
    }

    public static bool HasZoneIdentifier(string filePath)
    {
        try
        {
            return GetFileAttributesW(filePath + ":Zone.Identifier") != INVALID_FILE_ATTRIBUTES;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryFindModuleBaseInProcess(uint pid, string moduleName, out IntPtr baseAddress)
    {
        baseAddress = IntPtr.Zero;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            proc.Refresh();
            foreach (ProcessModule mod in proc.Modules)
            {
                if (string.Equals(mod.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase))
                {
                    baseAddress = mod.BaseAddress;
                    return true;
                }
            }
        }
        catch
        {
            // Ignore access errors
        }
        return false;
    }

    private static string ReadHookLogTail()
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "TrayCleaner_hook.log");
            if (!File.Exists(path)) return "hookLog=none";
            var lines = File.ReadAllLines(path);
            var tail = lines.TakeLast(4);
            return "hookLog=[" + string.Join(" | ", tail) + "]";
        }
        catch (Exception ex)
        {
            return $"hookLogErr={ex.Message}";
        }
    }

    public Task<bool> EnsureAttachedAsync(string? dllPath = null, CancellationToken ct = default)
        => EnsureAttachedWithModeAsync(AttachMode.Auto, dllPath, ct);

    public async Task<bool> EnsureAttachedWithModeAsync(AttachMode mode, string? dllPath = null, CancellationToken ct = default)
    {
        var existing = await _pipe.PingAsync(350, ct).ConfigureAwait(false);
        if (existing is { Ok: true })
        {
            LastAttachResult = new AttachResult { Success = true, MethodUsed = "existing" };
            return true;
        }

        dllPath ??= ResolveDllPath();
        if (!File.Exists(dllPath))
            throw new FileNotFoundException("找不到 TrayHook.dll，请先编译原生 Hook 模块。", dllPath);

        var hTray = FindWindowW("Shell_TrayWnd", null);
        if (hTray == IntPtr.Zero)
            throw new InvalidOperationException("未找到 Windows 任务栏窗口 (Shell_TrayWnd)。");

        var trayTid = GetWindowThreadProcessId(hTray, out var explorerPid);
        if (trayTid == 0 || explorerPid == 0)
            throw new InvalidOperationException("无法获取 explorer.exe 任务栏线程 ID。");

        var hasMotw = HasZoneIdentifier(dllPath);
        var notes = new List<string>
        {
            $"OS={Environment.OSVersion.Version}",
            $"explorerPid={explorerPid}",
            $"trayTid={trayTid}",
            $"zoneId={hasMotw}"
        };

        var hMod = LoadLibraryW(dllPath);
        if (hMod == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "加载 TrayHook.dll 失败。");

        try
        {
            if (mode is AttachMode.Auto or AttachMode.CallWndProc)
            {
                var (ok, detail) = await TryHookAttachAsync(WH_CALLWNDPROC, "CallWndHookProc", hMod, hTray, trayTid, useSendMessage: true, ct).ConfigureAwait(false);
                notes.Add($"WH_CALLWNDPROC:{detail}");
                if (ok)
                {
                    LastAttachResult = new AttachResult
                    {
                        Success = true,
                        MethodUsed = "WH_CALLWNDPROC",
                        Diagnostic = string.Join("; ", notes),
                        HasZoneIdentifier = hasMotw
                    };
                    return true;
                }
            }

            if (mode is AttachMode.Auto or AttachMode.GetMessage)
            {
                var (ok, detail) = await TryHookAttachAsync(WH_GETMESSAGE, "HookProc", hMod, hTray, trayTid, useSendMessage: false, ct).ConfigureAwait(false);
                notes.Add($"WH_GETMESSAGE:{detail}");
                if (ok)
                {
                    LastAttachResult = new AttachResult
                    {
                        Success = true,
                        MethodUsed = "WH_GETMESSAGE",
                        Diagnostic = string.Join("; ", notes),
                        HasZoneIdentifier = hasMotw
                    };
                    return true;
                }
            }

            if (mode is AttachMode.Auto or AttachMode.RemoteThread)
            {
                var (ok, detail) = await TryRemoteThreadAttachAsync(dllPath, hMod, explorerPid, ct).ConfigureAwait(false);
                notes.Add($"RemoteThread:{detail}");
                if (ok)
                {
                    LastAttachResult = new AttachResult
                    {
                        Success = true,
                        MethodUsed = "CreateRemoteThread",
                        Diagnostic = string.Join("; ", notes),
                        HasZoneIdentifier = hasMotw
                    };
                    return true;
                }
            }
        }
        finally
        {
            FreeLibrary(hMod);
        }

        bool dllLoaded = TryFindModuleBaseInProcess(explorerPid, "TrayHook.dll", out _);
        notes.Add($"dllInExplorer={dllLoaded}");
        if (!string.IsNullOrEmpty(_pipe.LastPingError))
            notes.Add($"lastPing={_pipe.LastPingError}");
        notes.Add(ReadHookLogTail());

        LastAttachResult = new AttachResult
        {
            Success = false,
            MethodUsed = "none",
            Diagnostic = string.Join("; ", notes),
            HasZoneIdentifier = hasMotw
        };
        return false;
    }

    private async Task<(bool Ok, string Detail)> TryHookAttachAsync(
        int hookType,
        string exportName,
        IntPtr hMod,
        IntPtr hTray,
        uint trayTid,
        bool useSendMessage,
        CancellationToken ct)
    {
        var proc = GetProcAddress(hMod, exportName);
        if (proc == IntPtr.Zero)
            return (false, $"missing export {exportName} (err={Marshal.GetLastWin32Error()})");

        var hHook = SetWindowsHookExW(hookType, proc, hMod, trayTid);
        if (hHook == IntPtr.Zero)
            return (false, $"SetWindowsHookExW err={Marshal.GetLastWin32Error()}");

        try
        {
            var deadline = Environment.TickCount64 + 1200;
            while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
            {
                if (useSendMessage)
                {
                    SendMessageTimeoutW(hTray, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out _);
                }
                else
                {
                    PostMessageW(hTray, WM_NULL, IntPtr.Zero, IntPtr.Zero);
                    PostThreadMessageW(trayTid, WM_NULL, IntPtr.Zero, IntPtr.Zero);
                }

                await Task.Delay(80, ct).ConfigureAwait(false);
                var ping = await _pipe.PingAsync(250, ct).ConfigureAwait(false);
                if (ping is { Ok: true })
                    return (true, "ok");
            }
            return (false, "timeout");
        }
        finally
        {
            UnhookWindowsHookEx(hHook);
        }
    }

    private async Task<(bool Ok, string Detail)> TryRemoteThreadAttachAsync(
        string dllPath,
        IntPtr localMod,
        uint explorerPid,
        CancellationToken ct)
    {
        var localBootstrap = GetProcAddress(localMod, "BootstrapRemoteThread");
        if (localBootstrap == IntPtr.Zero)
            return (false, $"missing BootstrapRemoteThread (err={Marshal.GetLastWin32Error()})");

        var hKernel32 = GetModuleHandleW("kernel32.dll");
        var loadLibraryAddr = hKernel32 != IntPtr.Zero ? GetProcAddress(hKernel32, "LoadLibraryW") : IntPtr.Zero;
        if (loadLibraryAddr == IntPtr.Zero)
            return (false, "kernel32!LoadLibraryW not found");

        var hProc = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ,
            false,
            explorerPid);
        if (hProc == IntPtr.Zero)
            return (false, $"OpenProcess err={Marshal.GetLastWin32Error()}");

        IntPtr remoteMem = IntPtr.Zero;
        try
        {
            // Check if already loaded in explorer from a previous partial attempt
            if (!TryFindModuleBaseInProcess(explorerPid, "TrayHook.dll", out var remoteBase))
            {
                var pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
                remoteMem = VirtualAllocEx(hProc, IntPtr.Zero, (nuint)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                if (remoteMem == IntPtr.Zero)
                    return (false, $"VirtualAllocEx err={Marshal.GetLastWin32Error()}");

                if (!WriteProcessMemory(hProc, remoteMem, pathBytes, (nuint)pathBytes.Length, out _))
                    return (false, $"WriteProcessMemory err={Marshal.GetLastWin32Error()}");

                var hLoadThread = CreateRemoteThread(hProc, IntPtr.Zero, 0, loadLibraryAddr, remoteMem, 0, out _);
                if (hLoadThread == IntPtr.Zero)
                    return (false, $"CreateRemoteThread(LoadLibraryW) err={Marshal.GetLastWin32Error()}");

                try
                {
                    var wait = WaitForSingleObject(hLoadThread, 3000);
                    if (wait != 0)
                        return (false, $"LoadLibraryW thread wait={wait}");
                }
                finally
                {
                    CloseHandle(hLoadThread);
                }

                if (!TryFindModuleBaseInProcess(explorerPid, "TrayHook.dll", out remoteBase))
                    return (false, "DLL not mapped after LoadLibraryW");
            }

            long offset = localBootstrap.ToInt64() - localMod.ToInt64();
            var remoteBootstrap = new IntPtr(remoteBase.ToInt64() + offset);

            var hBootThread = CreateRemoteThread(hProc, IntPtr.Zero, 0, remoteBootstrap, IntPtr.Zero, 0, out _);
            if (hBootThread == IntPtr.Zero)
                return (false, $"CreateRemoteThread(Bootstrap) err={Marshal.GetLastWin32Error()}");

            uint bootExit = 99;
            try
            {
                WaitForSingleObject(hBootThread, 3000);
                GetExitCodeThread(hBootThread, out bootExit);
            }
            finally
            {
                CloseHandle(hBootThread);
            }

            var deadline = Environment.TickCount64 + 1200;
            while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
            {
                var ping = await _pipe.PingAsync(250, ct).ConfigureAwait(false);
                if (ping is { Ok: true })
                    return (true, "ok");
                await Task.Delay(80, ct).ConfigureAwait(false);
            }
            return (false, $"bootstrapExit={bootExit}, pipe timeout");
        }
        finally
        {
            if (remoteMem != IntPtr.Zero)
                VirtualFreeEx(hProc, remoteMem, 0, MEM_RELEASE);
            CloseHandle(hProc);
        }
    }

    public async Task<bool> DetachAsync(bool unhideAll, CancellationToken ct = default)
    {
        var ping = await _pipe.PingAsync(300, ct).ConfigureAwait(false);
        if (ping is not { Ok: true })
            return true;

        return await _pipe.UninstallAsync(unhideAll, ct).ConfigureAwait(false);
    }
}
