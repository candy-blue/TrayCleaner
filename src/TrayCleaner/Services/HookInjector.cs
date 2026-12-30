using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace TrayCleaner.Services;

public sealed class HookInjector
{
    private const int WH_GETMESSAGE = 3;
    private const string InitMessageName = "TrayCleaner_InitHook";

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, IntPtr lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    private readonly PipeClient _pipe;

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

    public async Task<bool> EnsureAttachedAsync(string? dllPath = null, CancellationToken ct = default)
    {
        var existing = await _pipe.PingAsync(350, ct).ConfigureAwait(false);
        if (existing is { Ok: true })
            return true;

        dllPath ??= ResolveDllPath();
        if (!File.Exists(dllPath))
            throw new FileNotFoundException("找不到 TrayHook.dll，请先编译原生 Hook 模块。", dllPath);

        var hTray = FindWindowW("Shell_TrayWnd", null);
        if (hTray == IntPtr.Zero)
            throw new InvalidOperationException("未找到 Windows 任务栏窗口 (Shell_TrayWnd)。");

        var trayTid = GetWindowThreadProcessId(hTray, out var explorerPid);
        if (trayTid == 0 || explorerPid == 0)
            throw new InvalidOperationException("无法获取 explorer.exe 任务栏线程 ID。");

        var hMod = LoadLibraryW(dllPath);
        if (hMod == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "加载 TrayHook.dll 失败。");

        var hookProc = GetProcAddress(hMod, "HookProc");
        if (hookProc == IntPtr.Zero)
        {
            FreeLibrary(hMod);
            throw new Win32Exception(Marshal.GetLastWin32Error(), "找不到导出函数 HookProc。");
        }

        var msgInit = RegisterWindowMessageW(InitMessageName);
        var hHook = SetWindowsHookExW(WH_GETMESSAGE, hookProc, hMod, trayTid);
        if (hHook == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            FreeLibrary(hMod);
            throw new Win32Exception(err, "SetWindowsHookExW 注入失败（请检查权限或安全软件拦截）。");
        }

        try
        {
            PostMessageW(hTray, msgInit, IntPtr.Zero, IntPtr.Zero);

            var deadline = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(80, ct).ConfigureAwait(false);
                var ping = await _pipe.PingAsync(300, ct).ConfigureAwait(false);
                if (ping is { Ok: true })
                    return true;

                // Retry message in case explorer processed queue right before hook registered
                PostMessageW(hTray, msgInit, IntPtr.Zero, IntPtr.Zero);
            }

            return false;
        }
        finally
        {
            UnhookWindowsHookEx(hHook);
            FreeLibrary(hMod);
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
