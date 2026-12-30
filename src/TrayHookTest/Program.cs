using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using TrayCleaner.Services;

namespace TrayHookTest;

internal static class Program
{
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint SeededIconId = 0xBEE0;
    private const string SeededTip = "TrayCleanerSeededTestIcon";
    private const uint TestIconId = 0xBEEF;
    private const string InitialTip = "TrayCleanerSelfTestIcon";
    private const string UpdatedTip = "TrayCleanerSelfTestIcon_Updated";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

    private static bool IsDllLoadedInProcess(uint pid, string dllName)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            proc.Refresh();
            foreach (ProcessModule mod in proc.Modules)
            {
                if (string.Equals(mod.ModuleName, dllName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static (int Hr, RECT Rect) GetIconRect(IntPtr hWnd, uint uId)
    {
        var ident = new NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = hWnd,
            uID = uId,
            guidItem = Guid.Empty
        };
        int hr = Shell_NotifyIconGetRect(ref ident, out var rect);
        return (hr, rect);
    }

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine($"OS Version: {Environment.OSVersion.Version}");

        var explorerPidBefore = HookInjector.GetExplorerPid();
        if (explorerPidBefore == 0)
        {
            Console.WriteLine("[FAIL] Could not find Shell_TrayWnd / explorer.exe");
            return 1;
        }
        Console.WriteLine($"Explorer PID before test: {explorerPidBefore}");

        // Create dummy message window
        var dummyWindow = new NativeWindow();
        dummyWindow.CreateHandle(new CreateParams { Caption = "TrayCleanerDummyHost" });
        using var appIcon = IconExtractor.CreateAppTrayIcon();

        var pipe = new PipeClient();
        var injector = new HookInjector(pipe);
        var dllPath = HookInjector.ResolveDllPath();
        Console.WriteLine($"Using TrayHook.dll: {dllPath}");

        bool seededIconAdded = false;
        bool iconAdded = false;
        bool attached = false;
        try
        {
            // 0. Add pre-existing dummy icon BEFORE injection (for Win10 ITrayNotifyWin8 + SEED test)
            if (Win10TrayEnumerator.IsSupportedOs)
            {
                var seededNid = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = dummyWindow.Handle,
                    uID = SeededIconId,
                    uFlags = NIF_ICON | NIF_TIP,
                    hIcon = appIcon.Handle,
                    szTip = SeededTip
                };
                if (!Shell_NotifyIconW(NIM_ADD, ref seededNid))
                {
                    Console.WriteLine("[FAIL] Shell_NotifyIconW(NIM_ADD) failed for seeded dummy icon");
                    return 3;
                }
                seededIconAdded = true;
                Thread.Sleep(200);
            }

            // 1. Verify Win10 ITrayNotifyWin8 enumerator
            List<PipeIconDto> enumerated = new();
            if (Win10TrayEnumerator.IsSupportedOs)
            {
                enumerated = Win10TrayEnumerator.Enumerate();
                Console.WriteLine($"[PASS] Win10 ITrayNotify enumerated {enumerated.Count} live icons");
                foreach (var item in enumerated.Take(5))
                {
                    Console.WriteLine($"       - {item.ExeName} | tip='{item.Tooltip}' | uid={item.UId} | hasGuid={item.HasGuid} | iconB64Len={item.IconBgraBase64.Length}");
                }
            }
            else
            {
                Console.WriteLine("[INFO] Windows 11 22H2+ detected, skipping Win10 ITrayNotify enumeration");
            }

            // 2. Inject TrayHook.dll via Stage 1 (Auto -> WH_CALLWNDPROC) and verify PING
            attached = injector.EnsureAttachedWithModeAsync(AttachMode.Auto, dllPath).GetAwaiter().GetResult();
            if (!attached)
            {
                Console.WriteLine($"[FAIL] Failed to inject TrayHook.dll or connect to pipe: {injector.LastAttachResult.Diagnostic}");
                return 2;
            }
            var ping = pipe.PingAsync(1000).GetAwaiter().GetResult();
            Console.WriteLine($"[PASS] Injected TrayHook.dll via {injector.LastAttachResult.MethodUsed} and connected to pipe (explorer pid={ping?.Pid}, ver={ping?.Version})");

            var ownHwnd = unchecked((ulong)dummyWindow.Handle.ToInt64());

            // 2b. Test SEED + hide + restore for pre-existing icon (Win10)
            if (seededIconAdded)
            {
                if (!pipe.SeedIconsAsync(enumerated).GetAwaiter().GetResult())
                {
                    Console.WriteLine("[FAIL] SEED returned false");
                    return 15;
                }
                var seededDto = enumerated.FirstOrDefault(i => i.Hwnd == ownHwnd && i.UId == SeededIconId);
                if (seededDto == null)
                {
                    Console.WriteLine("[FAIL] Seeded dummy icon not found in Win10 ITrayNotify enumeration");
                    return 16;
                }
                var seededBefore = GetIconRect(dummyWindow.Handle, SeededIconId);
                var seededVisBefore = pipe.CheckToolbarAsync(SeededTip).GetAwaiter().GetResult();
                Console.WriteLine($"[INFO] Seeded icon before hide: hr=0x{seededBefore.Hr:X8} ({seededBefore.Rect.left},{seededBefore.Rect.top})-({seededBefore.Rect.right},{seededBefore.Rect.bottom}), {seededVisBefore}");
                if (!seededVisBefore.IsVisible)
                {
                    Console.WriteLine("[FAIL] Seeded icon was not visible in taskbar or overflow before hide!");
                    return 16;
                }

                var (sHideOk, sHideRaw) = pipe.SetHiddenAsync(seededDto.Hwnd, seededDto.UId, seededDto.HasGuid, seededDto.Guid, true).GetAwaiter().GetResult();
                if (!sHideOk)
                {
                    Console.WriteLine($"[FAIL] Seeded SET_HIDDEN(true) failed (rawResult={sHideRaw}, resp={pipe.LastSetHiddenResponse})");
                    return 17;
                }
                Thread.Sleep(250);
                var seededHidden = GetIconRect(dummyWindow.Handle, SeededIconId);
                var seededVisHidden = pipe.CheckToolbarAsync(SeededTip).GetAwaiter().GetResult();
                Console.WriteLine($"[INFO] Seeded icon after hide: hr=0x{seededHidden.Hr:X8}, {seededVisHidden}");
                if (seededVisHidden.IsVisible)
                {
                    Console.WriteLine($"[FAIL] Seeded icon still visible in taskbar/overflow after hide! {seededVisHidden}");
                    return 18;
                }
                Console.WriteLine($"[PASS] Seeded pre-existing icon hidden from both taskbar and overflow ({seededVisHidden})");

                var (sShowOk, sShowRaw) = pipe.SetHiddenAsync(seededDto.Hwnd, seededDto.UId, seededDto.HasGuid, seededDto.Guid, false).GetAwaiter().GetResult();
                if (!sShowOk)
                {
                    Console.WriteLine($"[FAIL] Seeded SET_HIDDEN(false) failed (rawResult={sShowRaw}, resp={pipe.LastSetHiddenResponse})");
                    return 19;
                }
                Thread.Sleep(250);
                var seededRestored = GetIconRect(dummyWindow.Handle, SeededIconId);
                var seededVisRestored = pipe.CheckToolbarAsync(SeededTip).GetAwaiter().GetResult();
                Console.WriteLine($"[INFO] Seeded icon after restore: hr=0x{seededRestored.Hr:X8}, {seededVisRestored}");
                if (!seededVisRestored.IsVisible)
                {
                    Console.WriteLine($"[FAIL] Seeded icon failed to restore in taskbar/overflow! {seededVisRestored}");
                    return 20;
                }
                Console.WriteLine($"[PASS] Seeded pre-existing icon restored ({seededVisRestored})");
            }

            // 3. Add our own live dummy tray icon AFTER injection and verify TrayHook captured it
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = dummyWindow.Handle,
                uID = TestIconId,
                uFlags = NIF_ICON | NIF_TIP,
                hIcon = appIcon.Handle,
                szTip = InitialTip
            };
            if (!Shell_NotifyIconW(NIM_ADD, ref nid))
            {
                Console.WriteLine("[FAIL] Shell_NotifyIconW(NIM_ADD) failed for dummy icon");
                return 3;
            }
            iconAdded = true;
            Thread.Sleep(200);

            var rectBefore = GetIconRect(dummyWindow.Handle, TestIconId);
            var visBefore = pipe.CheckToolbarAsync(InitialTip).GetAwaiter().GetResult();
            Console.WriteLine($"[INFO] Dummy icon before hide: hr=0x{rectBefore.Hr:X8} ({rectBefore.Rect.left},{rectBefore.Rect.top})-({rectBefore.Rect.right},{rectBefore.Rect.bottom}), {visBefore}");
            if (!visBefore.IsVisible)
            {
                Console.WriteLine("[FAIL] Live dummy icon was not visible before hide!");
                return 4;
            }

            var list = pipe.ListIconsAsync().GetAwaiter().GetResult();
            var dummyDto = list.FirstOrDefault(i => i.Hwnd == ownHwnd && i.UId == TestIconId);
            if (dummyDto == null)
            {
                Console.WriteLine($"[FAIL] Dummy icon was NOT captured in LIST (total={list.Count})");
                foreach (var i in list) Console.WriteLine($"       found: hwnd=0x{i.Hwnd:X} uid={i.UId} tip='{i.Tooltip}'");
                return 4;
            }
            Console.WriteLine($"[PASS] Captured dummy tray icon ({dummyDto.Tooltip}), exe={dummyDto.ExeName}, iconB64Len={dummyDto.IconBgraBase64.Length}");

            // 4. Hide dummy icon
            var (hideOk, hideRaw) = pipe.SetHiddenAsync(dummyDto.Hwnd, dummyDto.UId, dummyDto.HasGuid, dummyDto.Guid, true).GetAwaiter().GetResult();
            if (!hideOk)
            {
                Console.WriteLine($"[FAIL] SET_HIDDEN(true) returned ok=false (rawResult={hideRaw}, resp={pipe.LastSetHiddenResponse})");
                return 5;
            }
            Thread.Sleep(250);

            var rectHidden = GetIconRect(dummyWindow.Handle, TestIconId);
            var visHidden = pipe.CheckToolbarAsync(InitialTip).GetAwaiter().GetResult();
            var listAfterHide = pipe.ListIconsAsync().GetAwaiter().GetResult();
            var dummyAfterHide = listAfterHide.FirstOrDefault(i => i.Hwnd == ownHwnd && i.UId == TestIconId);
            Console.WriteLine($"[INFO] Dummy icon after hide: hr=0x{rectHidden.Hr:X8}, {visHidden}");
            if (visHidden.IsVisible)
            {
                Console.WriteLine($"[FAIL] Live dummy icon still visible in taskbar/overflow after hide! {visHidden}");
                return 6;
            }
            if (dummyAfterHide is not { IsHidden: true })
            {
                Console.WriteLine("[FAIL] LIST does not report isHidden=true for dummy icon");
                return 7;
            }
            Console.WriteLine($"[PASS] Hidden live dummy icon from both taskbar and overflow ({visHidden})");

            // 5. Modify dummy icon tooltip while hidden -> must STAY hidden & update tooltip
            nid.uFlags = NIF_TIP;
            nid.szTip = UpdatedTip;
            Shell_NotifyIconW(NIM_MODIFY, ref nid);
            Thread.Sleep(250);

            var rectAfterModify = GetIconRect(dummyWindow.Handle, TestIconId);
            var visAfterModify = pipe.CheckToolbarAsync(UpdatedTip).GetAwaiter().GetResult();
            var listAfterModify = pipe.ListIconsAsync().GetAwaiter().GetResult();
            var dummyAfterModify = listAfterModify.FirstOrDefault(i => i.Hwnd == ownHwnd && i.UId == TestIconId);
            Console.WriteLine($"[INFO] Dummy icon after NIM_MODIFY: hr=0x{rectAfterModify.Hr:X8}, {visAfterModify}");
            if (visAfterModify.IsVisible)
            {
                Console.WriteLine($"[FAIL] Dummy icon became visible after NIM_MODIFY! {visAfterModify}");
                return 8;
            }
            if (dummyAfterModify == null || dummyAfterModify.Tooltip != UpdatedTip || !dummyAfterModify.IsHidden)
            {
                Console.WriteLine($"[FAIL] Expected updated tooltip '{UpdatedTip}' and isHidden=true, got '{dummyAfterModify?.Tooltip}' isHidden={dummyAfterModify?.IsHidden}");
                return 9;
            }
            Console.WriteLine($"[PASS] Kept dummy icon hidden across NIM_MODIFY and updated tooltip ({dummyAfterModify.Tooltip}, {visAfterModify})");

            // 6. Restore dummy icon
            var (showOk, showRaw) = pipe.SetHiddenAsync(dummyDto.Hwnd, dummyDto.UId, dummyDto.HasGuid, dummyDto.Guid, false).GetAwaiter().GetResult();
            if (!showOk)
            {
                Console.WriteLine($"[FAIL] SET_HIDDEN(false) returned ok=false (rawResult={showRaw}, resp={pipe.LastSetHiddenResponse})");
                return 10;
            }
            Thread.Sleep(250);

            var rectRestored = GetIconRect(dummyWindow.Handle, TestIconId);
            var visRestored = pipe.CheckToolbarAsync(UpdatedTip).GetAwaiter().GetResult();
            Console.WriteLine($"[INFO] Dummy icon after restore: hr=0x{rectRestored.Hr:X8} ({rectRestored.Rect.left},{rectRestored.Rect.top})-({rectRestored.Rect.right},{rectRestored.Rect.bottom}), {visRestored}");
            if (!visRestored.IsVisible)
            {
                Console.WriteLine($"[FAIL] Live dummy icon failed to restore in taskbar/overflow! {visRestored}");
                return 11;
            }
            Console.WriteLine($"[PASS] Restored live dummy icon ({visRestored})");

            // 7. Detach and verify DLL unloaded from explorer.exe
            var detached = injector.DetachAsync(unhideAll: true).GetAwaiter().GetResult();
            attached = false;
            if (!detached)
            {
                Console.WriteLine("[FAIL] UNINSTALL returned false");
                return 12;
            }

            bool unloaded = false;
            for (int attempt = 0; attempt < 25; attempt++)
            {
                Thread.Sleep(150);
                if (!IsDllLoadedInProcess(explorerPidBefore, "TrayHook.dll"))
                {
                    unloaded = true;
                    break;
                }
            }
            if (!unloaded)
            {
                Console.WriteLine("[FAIL] TrayHook.dll is still loaded in explorer.exe after UNINSTALL");
                return 13;
            }
            Console.WriteLine("[PASS] Cleanly detached and unloaded TrayHook.dll from explorer.exe");

            // Verify explorer.exe PID unchanged even after a 1s settle wait
            Thread.Sleep(1000);
            var explorerPidAfter = HookInjector.GetExplorerPid();
            if (explorerPidAfter != explorerPidBefore)
            {
                Console.WriteLine($"[FAIL] explorer.exe PID changed! {explorerPidBefore} -> {explorerPidAfter}");
                return 14;
            }
            Console.WriteLine($"[PASS] explorer.exe remained stable with identical PID {explorerPidAfter} (after 1s post-unload wait)");

            // 8. Verify Stage 3 (CreateRemoteThread fallback) attach + ping + clean unload
            bool rtAttached = injector.EnsureAttachedWithModeAsync(AttachMode.RemoteThread, dllPath).GetAwaiter().GetResult();
            if (!rtAttached)
            {
                Console.WriteLine($"[FAIL] CreateRemoteThread fallback failed: {injector.LastAttachResult.Diagnostic}");
                return 21;
            }
            var rtPing = pipe.PingAsync(1000).GetAwaiter().GetResult();
            Console.WriteLine($"[PASS] CreateRemoteThread fallback attached via {injector.LastAttachResult.MethodUsed} (explorer pid={rtPing?.Pid})");

            if (!injector.DetachAsync(unhideAll: true).GetAwaiter().GetResult())
            {
                Console.WriteLine("[FAIL] CreateRemoteThread UNINSTALL returned false");
                return 22;
            }
            bool rtUnloaded = false;
            for (int attempt = 0; attempt < 25; attempt++)
            {
                Thread.Sleep(150);
                if (!IsDllLoadedInProcess(explorerPidBefore, "TrayHook.dll"))
                {
                    rtUnloaded = true;
                    break;
                }
            }
            if (!rtUnloaded)
            {
                Console.WriteLine("[FAIL] TrayHook.dll still loaded in explorer.exe after CreateRemoteThread UNINSTALL");
                return 23;
            }
            Thread.Sleep(800);
            var explorerPidFinal = HookInjector.GetExplorerPid();
            if (explorerPidFinal != explorerPidBefore)
            {
                Console.WriteLine($"[FAIL] explorer.exe PID changed after CreateRemoteThread test! {explorerPidBefore} -> {explorerPidFinal}");
                return 24;
            }
            Console.WriteLine($"[PASS] CreateRemoteThread cleanly detached and unloaded; explorer.exe PID unchanged ({explorerPidFinal})");

            return 0;
        }
        finally
        {
            if (attached)
            {
                try { injector.DetachAsync(unhideAll: true).GetAwaiter().GetResult(); } catch { }
            }
            if (iconAdded)
            {
                var del = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = dummyWindow.Handle,
                    uID = TestIconId
                };
                Shell_NotifyIconW(NIM_DELETE, ref del);
            }
            if (seededIconAdded)
            {
                var del = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = dummyWindow.Handle,
                    uID = SeededIconId
                };
                Shell_NotifyIconW(NIM_DELETE, ref del);
            }
            dummyWindow.DestroyHandle();
        }
    }
}
