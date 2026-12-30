using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TrayCleaner.Services;

public static class Win10TrayEnumerator
{
    private static readonly Guid ClsidTrayNotify = new("25DEAD04-1EAC-4911-9E3A-AD0A4AB560FD");
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYITEM
    {
        public IntPtr pszExeName;
        public IntPtr pszTip;
        public IntPtr hIcon;
        public IntPtr hWnd;
        public uint dwPreference;
        public uint uID;
        public Guid guidItem;
    }

    [ComImport]
    [Guid("D782CCBA-AFB0-43F1-94DB-FDA3779EACCB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INotificationCb
    {
        [PreserveSig]
        int Notify(uint nEvent, ref NOTIFYITEM notifyItem);
    }

    [ComImport]
    [Guid("D133CE13-3537-48BA-93A7-AFCD5D2053B4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITrayNotifyWin8
    {
        [PreserveSig]
        int RegisterCallback([MarshalAs(UnmanagedType.Interface)] INotificationCb callback, out uint handle);

        [PreserveSig]
        int UnregisterCallback(uint handle);

        [PreserveSig]
        int SetPreference(ref NOTIFYITEM notifyItem);

        [PreserveSig]
        int EnableAutoTray(int enabled);

        [PreserveSig]
        int DoAction(int enable);
    }

    private sealed class CollectorCallback : INotificationCb
    {
        public List<PipeIconDto> Items { get; } = new();
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

        public int Notify(uint nEvent, ref NOTIFYITEM item)
        {
            try
            {
                if (item.hWnd == IntPtr.Zero || !IsWindow(item.hWnd))
                    return 0;

                var hasGuid = item.guidItem != Guid.Empty;
                var guidStr = hasGuid ? item.guidItem.ToString("D") : string.Empty;
                var hwndVal = unchecked((ulong)item.hWnd.ToInt64());
                var key = hasGuid ? $"guid:{guidStr}" : $"hwnd:{hwndVal}:uid:{item.uID}";
                if (!_seen.Add(key))
                    return 0;

                GetWindowThreadProcessId(item.hWnd, out var pid);
                var exePath = QueryExePath(pid);
                if (string.IsNullOrEmpty(exePath))
                {
                    exePath = item.pszExeName != IntPtr.Zero ? (Marshal.PtrToStringUni(item.pszExeName) ?? "") : "";
                }
                var exeName = !string.IsNullOrEmpty(exePath) ? Path.GetFileName(exePath) : "";
                var tip = item.pszTip != IntPtr.Zero ? (Marshal.PtrToStringUni(item.pszTip) ?? "") : "";

                var iconB64 = IconExtractor.ExtractHIconToBgraBase64(item.hIcon);

                Items.Add(new PipeIconDto
                {
                    Hwnd = hwndVal,
                    UId = item.uID,
                    HasGuid = hasGuid,
                    Guid = guidStr,
                    Pid = pid,
                    ExePath = exePath,
                    ExeName = exeName,
                    Tooltip = tip,
                    IconBgraBase64 = iconB64
                });
            }
            catch
            {
                // Keep enumeration resilient against transient shell items
            }
            return 0;
        }

        private static string QueryExePath(uint pid)
        {
            if (pid == 0) return string.Empty;
            var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return string.Empty;
            try
            {
                var sb = new StringBuilder(512);
                uint size = (uint)sb.Capacity;
                return QueryFullProcessImageNameW(hProc, 0, sb, ref size) ? sb.ToString(0, (int)size) : string.Empty;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }
    }

    public static bool IsSupportedOs => Environment.OSVersion.Version.Build < 22621;

    public static List<PipeIconDto> Enumerate()
    {
        if (!IsSupportedOs)
            return new List<PipeIconDto>();

        List<PipeIconDto>? collected = null;
        var thread = new Thread(() =>
        {
            object? comObj = null;
            ITrayNotifyWin8? trayNotify = null;
            uint cookie = 0;
            bool registered = false;
            try
            {
                var type = Type.GetTypeFromCLSID(ClsidTrayNotify);
                if (type == null) return;

                comObj = Activator.CreateInstance(type);
                trayNotify = comObj as ITrayNotifyWin8;
                if (trayNotify == null) return;

                var cb = new CollectorCallback();
                int hr = trayNotify.RegisterCallback(cb, out cookie);
                if (hr == 0)
                {
                    registered = true;
                    // Give COM callback a tiny window to deliver all existing items
                    Thread.Sleep(50);
                    collected = cb.Items;
                }
            }
            catch
            {
                collected = new List<PipeIconDto>();
            }
            finally
            {
                if (registered && trayNotify != null)
                {
                    try { trayNotify.UnregisterCallback(cookie); } catch { }
                }
                if (comObj != null && Marshal.IsComObject(comObj))
                {
                    try { Marshal.ReleaseComObject(comObj); } catch { }
                }
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(3000);

        return collected ?? new List<PipeIconDto>();
    }
}
