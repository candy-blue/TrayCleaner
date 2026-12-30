#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <commctrl.h>
#include <shellapi.h>
#include <objbase.h>
#include <sddl.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <vector>

#include "ShellTrayStructs.h"
#include "Protocol.h"

#pragma comment(lib, "Comctl32.lib")
#pragma comment(lib, "User32.lib")
#pragma comment(lib, "Gdi32.lib")
#pragma comment(lib, "Advapi32.lib")
#pragma comment(lib, "Ole32.lib")

namespace TrayHook {

constexpr UINT_PTR SUBCLASS_ID = 0x5443484Bu; // 'TCHK'

struct IconRecord {
    uint64_t     hwnd = 0;
    uint32_t     uID = 0;
    bool         hasGuid = false;
    GUID         guidItem = {};
    uint32_t     pid = 0;
    std::wstring exePath;
    std::wstring exeName;
    std::wstring tooltip;
    std::string  iconBase64;
    bool         isHidden = false;
    uint64_t     lastSeenTick = 0;
    uint32_t     origCbSize = sizeof(NOTIFYICONDATA32W);
    uint32_t     origCbData = sizeof(SHELLTRAYDATA);
    uint64_t     origWParam = 0;
    std::vector<uint8_t> rawPacket;
    uint64_t     id = 0;
};

struct DispatchHideRequest {
    uint64_t hwnd = 0;
    uint32_t uID = 0;
    bool     hasGuid = false;
    GUID     guidItem = {};
    bool     hidden = false;
    bool     found = false;
    bool     ok = false;
    LRESULT  rawResult = 0;
    uint32_t origCbSize = 0;
    uint32_t origCbData = 0;
    uint32_t origFlags = 0;
};

struct DispatchCheckToolbarRequest {
    std::wstring tipMatch;
    bool inTaskbarVisible = false;
    bool inOverflowVisible = false;
    bool inTaskbarHidden = false;
    bool inOverflowHidden = false;
};

struct SeedItem {
    uint64_t     hwnd = 0;
    uint32_t     uID = 0;
    bool         hasGuid = false;
    GUID         guidItem = {};
    std::wstring exePath;
    std::wstring exeName;
    std::wstring tooltip;
    std::string  iconBase64;
};

struct BoolGuard {
    bool& ref;
    bool prev;
    explicit BoolGuard(bool& r, bool value) : ref(r), prev(r) { ref = value; }
    ~BoolGuard() { ref = prev; }
};

static HMODULE              g_dllModule = nullptr;
static HMODULE              g_pinnedModule = nullptr;
static HWND                 g_hTrayWnd = nullptr;
static UINT                 g_msgInit = 0;
static UINT                 g_msgDispatch = 0;
static std::atomic<bool>    g_installed{ false };
static std::atomic<bool>    g_stopping{ false };
static std::atomic<bool>    g_unloadStarted{ false };
static std::atomic<bool>    g_loadedViaRemoteThread{ false };
static std::atomic<uint32_t> g_observedCbData{ SHELLTRAY_EXT_SIZE };
static HANDLE               g_stopEvent = nullptr;
static HANDLE               g_pipeThread = nullptr;

static std::mutex           g_diagMutex;

static void WriteHookDiag(const char* stage, DWORD err = 0, bool truncate = false) {
    std::lock_guard<std::mutex> lock(g_diagMutex);
    wchar_t tempDir[MAX_PATH] = {};
    DWORD len = GetTempPathW(_countof(tempDir), tempDir);
    if (len == 0 || len >= _countof(tempDir)) return;
    std::wstring path = std::wstring(tempDir) + L"TrayCleaner_hook.log";

    HANDLE hFile = CreateFileW(
        path.c_str(),
        GENERIC_WRITE,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        truncate ? CREATE_ALWAYS : OPEN_ALWAYS,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE) return;

    if (!truncate) {
        SetFilePointer(hFile, 0, nullptr, FILE_END);
    }

    SYSTEMTIME st = {};
    GetLocalTime(&st);
    char line[320] = {};
    int n = snprintf(line, sizeof(line),
        "[%02u:%02u:%02u.%03u] pid=%lu tid=%lu %s (err=%lu)\r\n",
        st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
        static_cast<unsigned long>(GetCurrentProcessId()),
        static_cast<unsigned long>(GetCurrentThreadId()),
        stage,
        static_cast<unsigned long>(err));
    if (n > 0) {
        DWORD written = 0;
        WriteFile(hFile, line, static_cast<DWORD>(n), &written, nullptr);
    }
    CloseHandle(hFile);
}

static std::mutex           g_mutex;
static std::vector<IconRecord> g_icons;
static uint64_t             g_nextIconId = 1;

static thread_local bool    g_inSyntheticCall = false;

static void EnsureMessagesRegistered() {
    if (g_msgInit == 0) {
        g_msgInit = RegisterWindowMessageW(MSG_INIT_HOOK_NAME);
    }
    if (g_msgDispatch == 0) {
        g_msgDispatch = RegisterWindowMessageW(MSG_DISPATCH_NAME);
    }
}

static bool IsSameGuid(const GUID& a, const GUID& b) {
    return memcmp(&a, &b, sizeof(GUID)) == 0;
}

static int FindIconIndexLocked(uint64_t hwnd, uint32_t uID, bool hasGuid, const GUID& guid) {
    if (hasGuid && !IsZeroGuid(guid)) {
        for (size_t i = 0; i < g_icons.size(); ++i) {
            if (g_icons[i].hasGuid && IsSameGuid(g_icons[i].guidItem, guid)) {
                return static_cast<int>(i);
            }
        }
    }
    for (size_t i = 0; i < g_icons.size(); ++i) {
        if (g_icons[i].hwnd == hwnd && g_icons[i].uID == uID && !g_icons[i].hasGuid) {
            return static_cast<int>(i);
        }
    }
    // Fallback match by hwnd+uID even if one side set NIF_GUID
    for (size_t i = 0; i < g_icons.size(); ++i) {
        if (g_icons[i].hwnd == hwnd && g_icons[i].uID == uID && hwnd != 0) {
            return static_cast<int>(i);
        }
    }
    return -1;
}

static void QueryProcessInfo(HWND hwnd, uint32_t& outPid, std::wstring& outPath, std::wstring& outName) {
    outPid = 0;
    outPath.clear();
    outName.clear();
    if (!hwnd) return;
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    outPid = pid;
    if (pid == 0) return;

    HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!hProc) return;
    wchar_t buf[MAX_PATH * 2] = {};
    DWORD size = static_cast<DWORD>(_countof(buf));
    if (QueryFullProcessImageNameW(hProc, 0, buf, &size) && size > 0) {
        outPath.assign(buf, size);
        size_t slash = outPath.find_last_of(L"\\/");
        outName = (slash == std::wstring::npos) ? outPath : outPath.substr(slash + 1);
    }
    CloseHandle(hProc);
}

static std::string ExtractIconBgraBase64(HICON hIcon) {
    if (!hIcon) return {};
    constexpr int kSize = 32;
    HDC screenDc = GetDC(nullptr);
    if (!screenDc) return {};

    HDC memDc = CreateCompatibleDC(screenDc);
    if (!memDc) {
        ReleaseDC(nullptr, screenDc);
        return {};
    }

    BITMAPINFO bmi = {};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = kSize;
    bmi.bmiHeader.biHeight = -kSize; // top-down
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HBITMAP hBmp = CreateDIBSection(screenDc, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!hBmp || !bits) {
        if (hBmp) DeleteObject(hBmp);
        DeleteDC(memDc);
        ReleaseDC(nullptr, screenDc);
        return {};
    }

    HGDIOBJ oldObj = SelectObject(memDc, hBmp);
    const size_t byteCount = static_cast<size_t>(kSize) * kSize * 4;
    memset(bits, 0, byteCount);

    BOOL drawn = DrawIconEx(memDc, 0, 0, hIcon, kSize, kSize, 0, nullptr, DI_NORMAL);
    std::string encoded;
    if (drawn) {
        const uint8_t* px = static_cast<const uint8_t*>(bits);
        bool anyVisible = false;
        bool anyAlpha = false;
        for (size_t i = 0; i < byteCount; i += 4) {
            if (px[i] | px[i + 1] | px[i + 2] | px[i + 3]) anyVisible = true;
            if (px[i + 3] != 0) anyAlpha = true;
        }
        if (anyVisible) {
            if (!anyAlpha) {
                // Legacy non-alpha icon: draw with DI_MASK to populate alpha
                std::vector<uint8_t> color(px, px + byteCount);
                memset(bits, 0, byteCount);
                if (DrawIconEx(memDc, 0, 0, hIcon, kSize, kSize, 0, nullptr, DI_MASK)) {
                    const uint8_t* mask = static_cast<const uint8_t*>(bits);
                    for (size_t i = 0; i < byteCount; i += 4) {
                        bool transparent = (mask[i] != 0 || mask[i + 1] != 0 || mask[i + 2] != 0);
                        color[i + 3] = transparent ? 0 : 255;
                    }
                    encoded = Base64Encode(color.data(), color.size());
                } else {
                    for (size_t i = 0; i < byteCount; i += 4) {
                        if (color[i] | color[i + 1] | color[i + 2]) color[i + 3] = 255;
                    }
                    encoded = Base64Encode(color.data(), color.size());
                }
            } else {
                encoded = Base64Encode(px, byteCount);
            }
        }
    }

    SelectObject(memDc, oldObj);
    DeleteObject(hBmp);
    DeleteDC(memDc);
    ReleaseDC(nullptr, screenDc);
    return encoded;
}

// Pure C / POD extraction function guarded by SEH (no C++ destructors inside __try).
struct RawCopyDataInfo {
    bool              valid;
    ULONG_PTR         dwData;
    DWORD             cbData;
    uint32_t          dwSignature;
    uint32_t          dwMessage;
    uint32_t          nidCbSize;
    uint32_t          hWndU32;
    uint32_t          uID;
    uint32_t          uFlags;
    uint32_t          hIconU32;
    wchar_t           szTip[128];
    bool              hasGuid;
    GUID              guidItem;
    bool              hasState;
    uint32_t          dwState;
    uint32_t          dwStateMask;
    uint32_t          rawLen;
    uint8_t           rawBuf[2048];
};

static bool SafeReadCopyData(LPARAM lParam, RawCopyDataInfo& out) {
    memset(&out, 0, sizeof(out));
    __try {
        const COPYDATASTRUCT* pcds = reinterpret_cast<const COPYDATASTRUCT*>(lParam);
        if (!pcds || !pcds->lpData) return false;
        out.dwData = pcds->dwData;
        out.cbData = pcds->cbData;
        if (pcds->dwData != SHELLTRAY_COPYDATA_ID) return false;
        if (pcds->cbData < 8 + 24) return false; // signature + message + minimal nid header

        const uint8_t* raw = static_cast<const uint8_t*>(pcds->lpData);
        memcpy(&out.dwSignature, raw, 4);
        if (out.dwSignature != SHELLTRAY_SIGNATURE) return false;
        memcpy(&out.dwMessage, raw + 4, 4);

        const size_t copyLen = (pcds->cbData < sizeof(out.rawBuf)) ? pcds->cbData : sizeof(out.rawBuf);
        memcpy(out.rawBuf, raw, copyLen);
        out.rawLen = static_cast<uint32_t>(copyLen);

        const SHELLTRAYDATA* hdr = reinterpret_cast<const SHELLTRAYDATA*>(out.rawBuf);
        out.nidCbSize = hdr->nid.cbSize;
        out.hWndU32   = hdr->nid.hWnd;
        out.uID       = hdr->nid.uID;
        out.uFlags    = hdr->nid.uFlags;
        out.hIconU32  = hdr->nid.hIcon;

        // Determine safe tip copy length
        if (pcds->cbData > 8 + 24) {
            size_t availTipBytes = pcds->cbData - (8 + 24);
            size_t maxTipBytes = (out.nidCbSize <= NID32W_V1_SIZE && out.nidCbSize >= 152) ? 128 : 256;
            if (availTipBytes > maxTipBytes) availTipBytes = maxTipBytes;
            size_t chars = availTipBytes / sizeof(wchar_t);
            if (chars > 127) chars = 127;
            memcpy(out.szTip, raw + 8 + 24, chars * sizeof(wchar_t));
            out.szTip[chars] = L'\0';
        }

        if (out.nidCbSize >= 288 && pcds->cbData >= 8 + 288) {
            out.hasState = true;
            out.dwState = hdr->nid.dwState;
            out.dwStateMask = hdr->nid.dwStateMask;
        }

        if (out.nidCbSize >= NID32W_V3_SIZE && pcds->cbData >= 8 + NID32W_V3_SIZE &&
            (out.uFlags & NIF_GUID) != 0 && !IsZeroGuid(hdr->nid.guidItem)) {
            out.hasGuid = true;
            out.guidItem = hdr->nid.guidItem;
        }

        out.valid = true;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        out.valid = false;
        return false;
    }
}

static LRESULT SendSyntheticStateChange(HWND hTrayWnd, const IconRecord& rec, bool hide, bool useGuid) {
    std::vector<uint8_t> buf;
    if (rec.rawPacket.size() >= sizeof(SHELLTRAYDATA)) {
        buf = rec.rawPacket;
    } else {
        const size_t targetSize = std::max<uint32_t>(g_observedCbData.load(), SHELLTRAY_EXT_SIZE);
        buf.assign(targetSize, 0);
        auto* hdr = reinterpret_cast<SHELLTRAYDATA*>(buf.data());
        hdr->nid.cbSize = sizeof(NOTIFYICONDATA32W);
        if (buf.size() >= SHELLTRAY_EXT_SIZE && !rec.exePath.empty()) {
            size_t copyChars = std::min<size_t>(rec.exePath.size(), 259);
            memcpy(buf.data() + sizeof(SHELLTRAYDATA), rec.exePath.c_str(), copyChars * sizeof(wchar_t));
        }
    }

    auto* hdr = reinterpret_cast<SHELLTRAYDATA*>(buf.data());
    hdr->dwSignature = SHELLTRAY_SIGNATURE;
    hdr->dwMessage   = NIM_MODIFY;
    if (hdr->nid.cbSize < NID32W_V2_SIZE) {
        hdr->nid.cbSize = sizeof(NOTIFYICONDATA32W);
    }
    hdr->nid.hWnd        = HandleToU32(reinterpret_cast<HANDLE>(static_cast<uintptr_t>(rec.hwnd)));
    hdr->nid.uID         = rec.uID;
    hdr->nid.uFlags      = NIF_STATE | (useGuid ? NIF_GUID : 0u);
    hdr->nid.dwState     = hide ? NIS_HIDDEN : 0u;
    hdr->nid.dwStateMask = NIS_HIDDEN;
    if (useGuid) {
        hdr->nid.guidItem = rec.guidItem;
    } else {
        hdr->nid.guidItem = {};
    }

    COPYDATASTRUCT cds = {};
    cds.dwData = SHELLTRAY_COPYDATA_ID;
    cds.cbData = static_cast<DWORD>(buf.size());
    cds.lpData = buf.data();

    WPARAM senderWp = rec.origWParam != 0
        ? static_cast<WPARAM>(rec.origWParam)
        : static_cast<WPARAM>(rec.hwnd);
    BoolGuard guard(g_inSyntheticCall, true);
    LRESULT res = DefSubclassProc(hTrayWnd, WM_COPYDATA, senderWp, reinterpret_cast<LPARAM>(&cds));
    if (res == 0 && rec.rawPacket.empty() && buf.size() != sizeof(SHELLTRAYDATA)) {
        cds.cbData = sizeof(SHELLTRAYDATA);
        res = DefSubclassProc(hTrayWnd, WM_COPYDATA, senderWp, reinterpret_cast<LPARAM>(&cds));
    }
    return res;
}

static void HandleApplyHidden(HWND hTrayWnd, DispatchHideRequest* req) {
    IconRecord snapshot;
    bool found = false;
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        int idx = FindIconIndexLocked(req->hwnd, req->uID, req->hasGuid, req->guidItem);
        if (idx >= 0) {
            if (req->hasGuid && !IsZeroGuid(req->guidItem) && !g_icons[idx].hasGuid) {
                g_icons[idx].hasGuid = true;
                g_icons[idx].guidItem = req->guidItem;
            }
            g_icons[idx].isHidden = req->hidden;
            snapshot = g_icons[idx];
            found = true;
        }
    }

    if (!found) {
        req->found = false;
        req->ok = false;
        return;
    }

    req->found = true;
    req->origCbSize = snapshot.origCbSize;
    req->origCbData = snapshot.origCbData;

    LRESULT res = SendSyntheticStateChange(hTrayWnd, snapshot, req->hidden, snapshot.hasGuid && !IsZeroGuid(snapshot.guidItem));
    if (res == 0 && snapshot.hasGuid) {
        // Fallback: retry addressing by hWnd + uID
        res = SendSyntheticStateChange(hTrayWnd, snapshot, req->hidden, false);
    }

    req->rawResult = res;
    req->ok = (res != 0);
}

static int HandleUnhideAll(HWND hTrayWnd) {
    std::vector<IconRecord> toRestore;
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        for (auto& rec : g_icons) {
            if (rec.isHidden) {
                rec.isHidden = false;
                toRestore.push_back(rec);
            }
        }
    }
    int restored = 0;
    for (const auto& rec : toRestore) {
        LRESULT res = SendSyntheticStateChange(hTrayWnd, rec, false, rec.hasGuid && !IsZeroGuid(rec.guidItem));
        if (res == 0 && rec.hasGuid) {
            res = SendSyntheticStateChange(hTrayWnd, rec, false, false);
        }
        if (res != 0) ++restored;
    }
    return restored;
}

static DWORD WINAPI UnloadThreadProc(LPVOID) {
    if (g_pipeThread) {
        WaitForSingleObject(g_pipeThread, 4000);
        CloseHandle(g_pipeThread);
        g_pipeThread = nullptr;
    }
    if (g_stopEvent) {
        CloseHandle(g_stopEvent);
        g_stopEvent = nullptr;
    }
    Sleep(200);
    g_loadedViaRemoteThread.store(false);
    HMODULE self = g_pinnedModule;
    g_pinnedModule = nullptr;
    if (self) {
        FreeLibraryAndExitThread(self, 0);
    }
    return 0;
}

static LRESULT CALLBACK TraySubclassProc(HWND hwnd, UINT uMsg, WPARAM wParam, LPARAM lParam, UINT_PTR uIdSubclass, DWORD_PTR dwRefData);

static void BeginUninstall(HWND hTrayWnd, bool unhideAll) {
    if (unhideAll) {
        HandleUnhideAll(hTrayWnd);
    }
    g_stopping.store(true);
    if (g_stopEvent) {
        SetEvent(g_stopEvent);
    }
    RemoveWindowSubclass(hTrayWnd, &TraySubclassProc, SUBCLASS_ID);
    g_installed.store(false);
    g_hTrayWnd = nullptr;

    if (!g_unloadStarted.exchange(true)) {
        HANDLE hThread = CreateThread(nullptr, 0, UnloadThreadProc, nullptr, 0, nullptr);
        if (hThread) CloseHandle(hThread);
    }
}

static bool SafeReadButtonText(HWND hToolbar, const TBBUTTON& btn, wchar_t* outBuf, size_t outChars) {
    outBuf[0] = L'\0';
    __try {
        LRESULT len = SendMessageW(hToolbar, TB_GETBUTTONTEXTW, static_cast<WPARAM>(btn.idCommand), reinterpret_cast<LPARAM>(outBuf));
        if (len > 0) {
            outBuf[outChars - 1] = L'\0';
            return true;
        }
        if (btn.iString > 0xFFFF && !IsBadStringPtrW(reinterpret_cast<LPCWSTR>(btn.iString), outChars)) {
            wcsncpy_s(outBuf, outChars, reinterpret_cast<LPCWSTR>(btn.iString), _TRUNCATE);
            return outBuf[0] != L'\0';
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        outBuf[0] = L'\0';
    }
    return false;
}

static void ScanToolbarForTip(HWND hToolbar, const std::wstring& tip, bool& outVisible, bool& outHidden) {
    if (!hToolbar || !IsWindow(hToolbar) || tip.empty()) return;
    LRESULT count = SendMessageW(hToolbar, TB_BUTTONCOUNT, 0, 0);
    if (count <= 0 || count > 512) return;
    for (LRESULT i = 0; i < count; ++i) {
        TBBUTTON btn = {};
        if (!SendMessageW(hToolbar, TB_GETBUTTON, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&btn))) {
            continue;
        }
        wchar_t text[512] = {};
        if (SafeReadButtonText(hToolbar, btn, text, _countof(text))) {
            std::wstring btnText(text);
            if (btnText.find(tip) != std::wstring::npos) {
                if ((btn.fsState & TBSTATE_HIDDEN) != 0) {
                    outHidden = true;
                } else {
                    outVisible = true;
                }
            }
        }
    }
}

static void HandleCheckToolbar(HWND hTrayWnd, DispatchCheckToolbarRequest* req) {
    req->inTaskbarVisible = false;
    req->inOverflowVisible = false;
    req->inTaskbarHidden = false;
    req->inOverflowHidden = false;

    HWND hTrayNotify = FindWindowExW(hTrayWnd, nullptr, L"TrayNotifyWnd", nullptr);
    HWND hSysPager = hTrayNotify ? FindWindowExW(hTrayNotify, nullptr, L"SysPager", nullptr) : nullptr;
    HWND hTaskbarToolbar = hSysPager ? FindWindowExW(hSysPager, nullptr, L"ToolbarWindow32", nullptr) : nullptr;
    ScanToolbarForTip(hTaskbarToolbar, req->tipMatch, req->inTaskbarVisible, req->inTaskbarHidden);

    HWND hOverflowWnd = FindWindowW(L"NotifyIconOverflowWindow", nullptr);
    HWND hOverflowToolbar = hOverflowWnd ? FindWindowExW(hOverflowWnd, nullptr, L"ToolbarWindow32", nullptr) : nullptr;
    ScanToolbarForTip(hOverflowToolbar, req->tipMatch, req->inOverflowVisible, req->inOverflowHidden);
}

struct TRAYDATA64 {
    HWND  hwnd;
    UINT  uID;
    UINT  uCallbackMessage;
    DWORD Reserved[2];
    HICON hIcon;
};

static bool SafeReadTrayData64(DWORD_PTR dwData, HWND& outHwnd, UINT& outUid, HICON& outIcon) {
    outHwnd = nullptr;
    outUid = 0;
    outIcon = nullptr;
    if (dwData <= 0x10000) return false;
    __try {
        const TRAYDATA64* pData = reinterpret_cast<const TRAYDATA64*>(dwData);
        HWND h = pData->hwnd;
        UINT u = pData->uID;
        HICON ico = pData->hIcon;
        if (!h || !IsWindow(h)) return false;
        outHwnd = h;
        outUid = u;
        outIcon = ico;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        outHwnd = nullptr;
        outUid = 0;
        outIcon = nullptr;
        return false;
    }
}

static void ScanToolbarIntoIcons(HWND hToolbar, std::vector<IconRecord>& discovered) {
    if (!hToolbar || !IsWindow(hToolbar)) return;
    LRESULT count = SendMessageW(hToolbar, TB_BUTTONCOUNT, 0, 0);
    if (count <= 0 || count > 512) return;

    for (LRESULT i = 0; i < count; ++i) {
        TBBUTTON btn = {};
        if (!SendMessageW(hToolbar, TB_GETBUTTON, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&btn))) {
            continue;
        }
        HWND targetHwnd = nullptr;
        UINT uID = 0;
        HICON hIcon = nullptr;
        if (!SafeReadTrayData64(btn.dwData, targetHwnd, uID, hIcon)) {
            continue;
        }

        IconRecord rec;
        rec.hwnd = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(targetHwnd));
        rec.uID = uID;
        rec.isHidden = (btn.fsState & TBSTATE_HIDDEN) != 0;
        rec.lastSeenTick = GetTickCount64();

        wchar_t text[512] = {};
        if (SafeReadButtonText(hToolbar, btn, text, _countof(text))) {
            rec.tooltip = text;
        }

        QueryProcessInfo(targetHwnd, rec.pid, rec.exePath, rec.exeName);
        if (hIcon) {
            rec.iconBase64 = ExtractIconBgraBase64(hIcon);
        }

        discovered.push_back(std::move(rec));
    }
}

static int HandleScanToolbar(HWND hTrayWnd) {
    std::vector<IconRecord> discovered;

    HWND hTrayNotify = FindWindowExW(hTrayWnd, nullptr, L"TrayNotifyWnd", nullptr);
    HWND hSysPager = hTrayNotify ? FindWindowExW(hTrayNotify, nullptr, L"SysPager", nullptr) : nullptr;
    HWND hTaskbarToolbar = hSysPager ? FindWindowExW(hSysPager, nullptr, L"ToolbarWindow32", nullptr) : nullptr;
    ScanToolbarIntoIcons(hTaskbarToolbar, discovered);

    HWND hOverflowWnd = FindWindowW(L"NotifyIconOverflowWindow", nullptr);
    HWND hOverflowToolbar = hOverflowWnd ? FindWindowExW(hOverflowWnd, nullptr, L"ToolbarWindow32", nullptr) : nullptr;
    ScanToolbarIntoIcons(hOverflowToolbar, discovered);

    std::lock_guard<std::mutex> lock(g_mutex);
    for (auto& d : discovered) {
        int idx = FindIconIndexLocked(d.hwnd, d.uID, false, {});
        if (idx < 0) {
            d.id = g_nextIconId++;
            g_icons.push_back(std::move(d));
        } else {
            IconRecord& rec = g_icons[idx];
            if (d.isHidden) rec.isHidden = true;
            if (rec.pid == 0 && d.pid != 0) rec.pid = d.pid;
            if (rec.exePath.empty() && !d.exePath.empty()) rec.exePath = std::move(d.exePath);
            if (rec.exeName.empty() && !d.exeName.empty()) rec.exeName = std::move(d.exeName);
            if (rec.tooltip.empty() && !d.tooltip.empty()) rec.tooltip = std::move(d.tooltip);
            if (rec.iconBase64.empty() && !d.iconBase64.empty()) rec.iconBase64 = std::move(d.iconBase64);
            rec.lastSeenTick = d.lastSeenTick;
        }
    }

    return static_cast<int>(discovered.size());
}

static LRESULT CALLBACK TraySubclassProc(HWND hwnd, UINT uMsg, WPARAM wParam, LPARAM lParam, UINT_PTR uIdSubclass, DWORD_PTR) {
    if (uMsg == g_msgDispatch) {
        switch (static_cast<DispatchOp>(wParam)) {
            case DispatchOp::ApplyHidden:
                if (lParam) {
                    HandleApplyHidden(hwnd, reinterpret_cast<DispatchHideRequest*>(lParam));
                }
                return 1;
            case DispatchOp::UnhideAll:
                return HandleUnhideAll(hwnd);
            case DispatchOp::Uninstall:
                BeginUninstall(hwnd, lParam != 0);
                return 1;
            case DispatchOp::CheckToolbar:
                if (lParam) {
                    HandleCheckToolbar(hwnd, reinterpret_cast<DispatchCheckToolbarRequest*>(lParam));
                }
                return 1;
            case DispatchOp::ScanToolbar:
                return HandleScanToolbar(hwnd);
            default:
                break;
        }
        return 0;
    }

    if (uMsg == WM_COPYDATA && !g_inSyntheticCall && !g_stopping.load()) {
        RawCopyDataInfo info;
        if (SafeReadCopyData(lParam, info) && info.valid) {
            HWND targetHwnd = HandleFromU32(info.hWndU32);
            uint64_t hwndVal = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(targetHwnd));
            bool shouldForceHide = false;

            if (info.dwMessage == NIM_DELETE) {
                std::lock_guard<std::mutex> lock(g_mutex);
                int idx = FindIconIndexLocked(hwndVal, info.uID, info.hasGuid, info.guidItem);
                if (idx >= 0) {
                    g_icons.erase(g_icons.begin() + idx);
                }
            } else if (info.dwMessage == NIM_ADD || info.dwMessage == NIM_MODIFY) {
                if (info.cbData >= sizeof(SHELLTRAYDATA) && info.cbData <= sizeof(info.rawBuf)) {
                    g_observedCbData.store(info.cbData);
                }
                // Capture icon outside mutex
                std::string newIconB64;
                if ((info.uFlags & NIF_ICON) != 0 && info.hIconU32 != 0) {
                    newIconB64 = ExtractIconBgraBase64(IconFromU32(info.hIconU32));
                }
                uint32_t pid = 0;
                std::wstring exePath, exeName;
                QueryProcessInfo(targetHwnd, pid, exePath, exeName);

                std::lock_guard<std::mutex> lock(g_mutex);
                int idx = FindIconIndexLocked(hwndVal, info.uID, info.hasGuid, info.guidItem);
                if (idx < 0) {
                    IconRecord rec;
                    rec.id = g_nextIconId++;
                    rec.hwnd = hwndVal;
                    rec.uID = info.uID;
                    rec.hasGuid = info.hasGuid;
                    rec.guidItem = info.guidItem;
                    rec.pid = pid;
                    rec.exePath = exePath;
                    rec.exeName = exeName;
                    rec.origCbSize = info.nidCbSize;
                    rec.origCbData = info.cbData;
                    rec.origWParam = static_cast<uint64_t>(wParam);
                    if (info.rawLen >= sizeof(SHELLTRAYDATA)) {
                        rec.rawPacket.assign(info.rawBuf, info.rawBuf + info.rawLen);
                    }
                    rec.lastSeenTick = GetTickCount64();
                    if ((info.uFlags & NIF_TIP) != 0) {
                        rec.tooltip = info.szTip;
                    }
                    if (!newIconB64.empty()) {
                        rec.iconBase64 = std::move(newIconB64);
                    }
                    if (info.hasState && (info.dwStateMask & NIS_HIDDEN) != 0 && (info.dwState & NIS_HIDDEN) != 0) {
                        rec.isHidden = true;
                    }
                    g_icons.push_back(std::move(rec));
                } else {
                    IconRecord& rec = g_icons[idx];
                    rec.hwnd = hwndVal;
                    rec.uID = info.uID;
                    if (info.hasGuid) {
                        rec.hasGuid = true;
                        rec.guidItem = info.guidItem;
                    }
                    if (pid != 0) rec.pid = pid;
                    if (!exePath.empty()) rec.exePath = exePath;
                    if (!exeName.empty()) rec.exeName = exeName;
                    if (info.nidCbSize > 0) rec.origCbSize = info.nidCbSize;
                    if (info.cbData > 0) rec.origCbData = info.cbData;
                    rec.origWParam = static_cast<uint64_t>(wParam);
                    if (info.rawLen >= sizeof(SHELLTRAYDATA)) {
                        rec.rawPacket.assign(info.rawBuf, info.rawBuf + info.rawLen);
                    }
                    rec.lastSeenTick = GetTickCount64();
                    if ((info.uFlags & NIF_TIP) != 0) {
                        rec.tooltip = info.szTip;
                    }
                    if (!newIconB64.empty()) {
                        rec.iconBase64 = std::move(newIconB64);
                    }
                    if (rec.isHidden) {
                        shouldForceHide = true;
                    }
                }
            }

            if (shouldForceHide) {
                std::vector<uint8_t> localBuf(info.rawBuf, info.rawBuf + info.rawLen);
                if (localBuf.size() < sizeof(SHELLTRAYDATA)) {
                    const size_t targetSize = std::max<size_t>(sizeof(SHELLTRAYDATA), g_observedCbData.load());
                    localBuf.resize(targetSize, 0);
                }
                auto* localHdr = reinterpret_cast<SHELLTRAYDATA*>(localBuf.data());
                localHdr->dwSignature = SHELLTRAY_SIGNATURE;
                if (localHdr->nid.cbSize < sizeof(NOTIFYICONDATA32W)) {
                    // Upgrade V1/V2/V3 to V4 safely; V1 szTip[64] fits inside szTip[128]
                    localHdr->nid.cbSize = sizeof(NOTIFYICONDATA32W);
                }
                localHdr->nid.uFlags |= NIF_STATE;
                localHdr->nid.dwState |= NIS_HIDDEN;
                localHdr->nid.dwStateMask |= NIS_HIDDEN;

                COPYDATASTRUCT localCds = {};
                localCds.dwData = SHELLTRAY_COPYDATA_ID;
                localCds.cbData = static_cast<DWORD>(localBuf.size());
                localCds.lpData = localBuf.data();

                BoolGuard guard(g_inSyntheticCall, true);
                return DefSubclassProc(hwnd, WM_COPYDATA, wParam, reinterpret_cast<LPARAM>(&localCds));
            }
        }
        return DefSubclassProc(hwnd, uMsg, wParam, lParam);
    }

    if (uMsg == WM_DESTROY) {
        g_stopping.store(true);
        if (g_stopEvent) SetEvent(g_stopEvent);
        RemoveWindowSubclass(hwnd, &TraySubclassProc, uIdSubclass);
        g_installed.store(false);
        g_hTrayWnd = nullptr;
    }

    return DefSubclassProc(hwnd, uMsg, wParam, lParam);
}

static std::string BuildListResponseJson() {
    std::vector<IconRecord> snapshot;
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        // Prune dead windows
        for (size_t i = g_icons.size(); i > 0; --i) {
            HWND h = reinterpret_cast<HWND>(static_cast<uintptr_t>(g_icons[i - 1].hwnd));
            if (!h || !IsWindow(h)) {
                g_icons.erase(g_icons.begin() + static_cast<ptrdiff_t>(i - 1));
            }
        }
        snapshot = g_icons;
    }

    std::string out = "{\"ok\":true,\"icons\":[";
    for (size_t i = 0; i < snapshot.size(); ++i) {
        const auto& r = snapshot[i];
        if (i > 0) out.push_back(',');
        char numBuf[128];
        snprintf(numBuf, sizeof(numBuf), "{\"hwnd\":%llu,\"uId\":%u,\"hasGuid\":%s,\"pid\":%u,\"isHidden\":%s,",
            static_cast<unsigned long long>(r.hwnd),
            r.uID,
            r.hasGuid ? "true" : "false",
            r.pid,
            r.isHidden ? "true" : "false");
        out += numBuf;
        out += "\"guid\":\"" + JsonEscape(r.hasGuid ? GuidToString(r.guidItem) : "") + "\",";
        out += "\"exePath\":\"" + JsonEscape(WideToUtf8(r.exePath)) + "\",";
        out += "\"exeName\":\"" + JsonEscape(WideToUtf8(r.exeName)) + "\",";
        out += "\"tooltip\":\"" + JsonEscape(WideToUtf8(r.tooltip)) + "\",";
        out += "\"iconBgraBase64\":\"" + r.iconBase64 + "\"}";
    }
    out += "]}";
    return out;
}

static void SeedIconsFromJson(const std::string& reqJson) {
    std::vector<std::string> items;
    if (!JsonExtractObjectsInArray(reqJson, "icons", items)) return;

    std::lock_guard<std::mutex> lock(g_mutex);
    for (const auto& obj : items) {
        uint64_t hwndVal = 0;
        uint64_t uidVal = 0;
        bool hasGuid = false;
        bool isHidden = false;
        std::string guidStr, exePathUtf8, exeNameUtf8, tooltipUtf8, iconB64;

        JsonGetUInt64(obj, "hwnd", hwndVal);
        JsonGetUInt64(obj, "uId", uidVal);
        JsonGetBool(obj, "hasGuid", hasGuid);
        JsonGetBool(obj, "isHidden", isHidden);
        JsonGetString(obj, "guid", guidStr);
        JsonGetString(obj, "exePath", exePathUtf8);
        JsonGetString(obj, "exeName", exeNameUtf8);
        JsonGetString(obj, "tooltip", tooltipUtf8);
        JsonGetString(obj, "iconBgraBase64", iconB64);

        HWND h = reinterpret_cast<HWND>(static_cast<uintptr_t>(hwndVal));
        if (!h || !IsWindow(h)) continue;

        GUID guid = {};
        if (hasGuid) {
            hasGuid = StringToGuid(guidStr, guid) && !IsZeroGuid(guid);
        }

        int idx = FindIconIndexLocked(hwndVal, static_cast<uint32_t>(uidVal), hasGuid, guid);
        if (idx < 0) {
            IconRecord rec;
            rec.id = g_nextIconId++;
            rec.hwnd = hwndVal;
            rec.uID = static_cast<uint32_t>(uidVal);
            rec.hasGuid = hasGuid;
            rec.guidItem = guid;
            rec.isHidden = isHidden;
            DWORD pid = 0;
            GetWindowThreadProcessId(h, &pid);
            rec.pid = pid;
            rec.exePath = Utf8ToWide(exePathUtf8);
            rec.exeName = Utf8ToWide(exeNameUtf8);
            rec.tooltip = Utf8ToWide(tooltipUtf8);
            rec.iconBase64 = std::move(iconB64);
            rec.lastSeenTick = GetTickCount64();
            g_icons.push_back(std::move(rec));
        } else {
            IconRecord& rec = g_icons[idx];
            if (isHidden) rec.isHidden = true;
            if (hasGuid && !rec.hasGuid) {
                rec.hasGuid = true;
                rec.guidItem = guid;
            }
            if (rec.exePath.empty() && !exePathUtf8.empty()) rec.exePath = Utf8ToWide(exePathUtf8);
            if (rec.exeName.empty() && !exeNameUtf8.empty()) rec.exeName = Utf8ToWide(exeNameUtf8);
            if (rec.tooltip.empty() && !tooltipUtf8.empty()) rec.tooltip = Utf8ToWide(tooltipUtf8);
            if (rec.iconBase64.empty() && !iconB64.empty()) rec.iconBase64 = std::move(iconB64);
        }
    }
}

static std::string HandleCommand(const std::string& req, bool& outShouldExitPipe) {
    outShouldExitPipe = false;
    std::string cmd;
    if (!JsonGetString(req, "cmd", cmd)) {
        return "{\"ok\":false,\"error\":\"missing cmd\"}";
    }

    if (cmd == "PING") {
        char buf[160];
        snprintf(buf, sizeof(buf), "{\"ok\":true,\"pid\":%u,\"version\":\"1.0.0\"}", GetCurrentProcessId());
        return buf;
    }

    if (cmd == "LIST") {
        return BuildListResponseJson();
    }

    if (cmd == "SEED") {
        SeedIconsFromJson(req);
        return "{\"ok\":true}";
    }

    if (cmd == "SCAN_TOOLBAR") {
        HWND tray = g_hTrayWnd;
        if (!tray || !IsWindow(tray)) {
            return "{\"ok\":false,\"error\":\"tray window unavailable\"}";
        }
        DWORD_PTR count = 0;
        LRESULT sent = SendMessageTimeoutW(
            tray, g_msgDispatch,
            static_cast<WPARAM>(DispatchOp::ScanToolbar),
            0, SMTO_ABORTIFHUNG, 4000, &count);
        if (!sent) {
            return "{\"ok\":false,\"error\":\"dispatch timeout\"}";
        }
        char buf[128];
        snprintf(buf, sizeof(buf), "{\"ok\":true,\"count\":%llu}", static_cast<unsigned long long>(count));
        return buf;
    }

    if (cmd == "SET_HIDDEN") {
        DispatchHideRequest dreq;
        uint64_t uidVal = 0;
        std::string guidStr;
        JsonGetUInt64(req, "hwnd", dreq.hwnd);
        JsonGetUInt64(req, "uId", uidVal);
        dreq.uID = static_cast<uint32_t>(uidVal);
        JsonGetBool(req, "hasGuid", dreq.hasGuid);
        JsonGetString(req, "guid", guidStr);
        JsonGetBool(req, "hidden", dreq.hidden);
        if (dreq.hasGuid) {
            dreq.hasGuid = StringToGuid(guidStr, dreq.guidItem) && !IsZeroGuid(dreq.guidItem);
        }

        HWND tray = g_hTrayWnd;
        if (!tray || !IsWindow(tray)) {
            return "{\"ok\":false,\"error\":\"tray window unavailable\"}";
        }
        DWORD_PTR smRes = 0;
        LRESULT sent = SendMessageTimeoutW(
            tray, g_msgDispatch,
            static_cast<WPARAM>(DispatchOp::ApplyHidden),
            reinterpret_cast<LPARAM>(&dreq),
            SMTO_ABORTIFHUNG, 3000, &smRes);
        if (!sent) {
            return "{\"ok\":false,\"error\":\"dispatch timeout\"}";
        }
        char buf[256];
        snprintf(buf, sizeof(buf), "{\"ok\":%s,\"found\":%s,\"rawResult\":%lld,\"origCbSize\":%u,\"origCbData\":%u}",
            dreq.ok ? "true" : "false",
            dreq.found ? "true" : "false",
            static_cast<long long>(dreq.rawResult),
            dreq.origCbSize,
            dreq.origCbData);
        return buf;
    }

    if (cmd == "UNHIDE_ALL") {
        HWND tray = g_hTrayWnd;
        if (!tray || !IsWindow(tray)) {
            return "{\"ok\":false,\"error\":\"tray window unavailable\"}";
        }
        DWORD_PTR count = 0;
        LRESULT sent = SendMessageTimeoutW(
            tray, g_msgDispatch,
            static_cast<WPARAM>(DispatchOp::UnhideAll),
            0, SMTO_ABORTIFHUNG, 3000, &count);
        if (!sent) {
            return "{\"ok\":false,\"error\":\"dispatch timeout\"}";
        }
        char buf[128];
        snprintf(buf, sizeof(buf), "{\"ok\":true,\"restored\":%llu}", static_cast<unsigned long long>(count));
        return buf;
    }

    if (cmd == "CHECK_TOOLBAR") {
        std::string tipUtf8;
        JsonGetString(req, "tip", tipUtf8);
        DispatchCheckToolbarRequest creq;
        creq.tipMatch = Utf8ToWide(tipUtf8);
        HWND tray = g_hTrayWnd;
        if (!tray || !IsWindow(tray)) {
            return "{\"ok\":false,\"error\":\"tray window unavailable\"}";
        }
        DWORD_PTR smRes = 0;
        LRESULT sent = SendMessageTimeoutW(
            tray, g_msgDispatch,
            static_cast<WPARAM>(DispatchOp::CheckToolbar),
            reinterpret_cast<LPARAM>(&creq),
            SMTO_ABORTIFHUNG, 3000, &smRes);
        if (!sent) {
            return "{\"ok\":false,\"error\":\"dispatch timeout\"}";
        }
        char buf[256];
        snprintf(buf, sizeof(buf),
            "{\"ok\":true,\"inTaskbarVisible\":%s,\"inOverflowVisible\":%s,\"inTaskbarHidden\":%s,\"inOverflowHidden\":%s}",
            creq.inTaskbarVisible ? "true" : "false",
            creq.inOverflowVisible ? "true" : "false",
            creq.inTaskbarHidden ? "true" : "false",
            creq.inOverflowHidden ? "true" : "false");
        return buf;
    }

    if (cmd == "UNINSTALL") {
        bool unhideAll = true;
        JsonGetBool(req, "unhideAll", unhideAll);
        HWND tray = g_hTrayWnd;
        if (tray && IsWindow(tray)) {
            DWORD_PTR smRes = 0;
            SendMessageTimeoutW(
                tray, g_msgDispatch,
                static_cast<WPARAM>(DispatchOp::Uninstall),
                unhideAll ? 1 : 0,
                SMTO_ABORTIFHUNG, 5000, &smRes);
        } else {
            g_stopping.store(true);
            if (g_stopEvent) SetEvent(g_stopEvent);
            if (!g_unloadStarted.exchange(true)) {
                HANDLE hThread = CreateThread(nullptr, 0, UnloadThreadProc, nullptr, 0, nullptr);
                if (hThread) CloseHandle(hThread);
            }
        }
        outShouldExitPipe = true;
        return "{\"ok\":true}";
    }

    return "{\"ok\":false,\"error\":\"unknown cmd\"}";
}

static bool ReadPipeLineOverlapped(HANDLE hPipe, HANDLE ioEvent, std::string& outLine) {
    outLine.clear();
    char chunk[4096];
    constexpr size_t kMaxBytes = 8 * 1024 * 1024;
    while (!g_stopping.load() && outLine.size() < kMaxBytes) {
        OVERLAPPED ov = {};
        ov.hEvent = ioEvent;
        ResetEvent(ioEvent);
        DWORD bytesRead = 0;
        BOOL ok = ReadFile(hPipe, chunk, sizeof(chunk), &bytesRead, &ov);
        if (!ok) {
            DWORD err = GetLastError();
            if (err == ERROR_IO_PENDING) {
                DWORD wr = WaitForSingleObject(ioEvent, 2000);
                if (wr != WAIT_OBJECT_0) {
                    CancelIo(hPipe);
                    return false;
                }
                if (!GetOverlappedResult(hPipe, &ov, &bytesRead, FALSE)) {
                    return false;
                }
            } else {
                return false;
            }
        }
        if (bytesRead == 0) return false;
        const char* nl = static_cast<const char*>(memchr(chunk, '\n', bytesRead));
        if (nl) {
            outLine.append(chunk, static_cast<size_t>(nl - chunk));
            if (!outLine.empty() && outLine.back() == '\r') outLine.pop_back();
            return true;
        }
        outLine.append(chunk, bytesRead);
    }
    return false;
}

static bool WritePipeAllOverlapped(HANDLE hPipe, HANDLE ioEvent, const std::string& data) {
    size_t offset = 0;
    while (offset < data.size()) {
        OVERLAPPED ov = {};
        ov.hEvent = ioEvent;
        ResetEvent(ioEvent);
        DWORD bytesWritten = 0;
        DWORD toWrite = static_cast<DWORD>(data.size() - offset);
        BOOL ok = WriteFile(hPipe, data.data() + offset, toWrite, &bytesWritten, &ov);
        if (!ok) {
            DWORD err = GetLastError();
            if (err == ERROR_IO_PENDING) {
                DWORD wr = WaitForSingleObject(ioEvent, 2000);
                if (wr != WAIT_OBJECT_0) {
                    CancelIo(hPipe);
                    return false;
                }
                if (!GetOverlappedResult(hPipe, &ov, &bytesWritten, FALSE)) {
                    return false;
                }
            } else {
                return false;
            }
        }
        offset += bytesWritten;
    }
    return true;
}

static DWORD WINAPI PipeServerThreadProc(LPVOID) {
    std::wstring pipeName = GetPipeName();
    HANDLE ioEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ioEvent) {
        WriteHookDiag("PipeServer CreateEventW failed", GetLastError());
        return 1;
    }

    PSECURITY_DESCRIPTOR pSD = nullptr;
    SECURITY_ATTRIBUTES sa = {};
    SECURITY_ATTRIBUTES* pSA = nullptr;
    if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
            L"D:(A;;GA;;;OW)(A;;GA;;;SY)(A;;GA;;;BA)S:(ML;;NW;;;ME)",
            SDDL_REVISION_1, &pSD, nullptr)) {
        sa.nLength = sizeof(sa);
        sa.lpSecurityDescriptor = pSD;
        sa.bInheritHandle = FALSE;
        pSA = &sa;
    } else {
        WriteHookDiag("PipeServer SDDL failed, using default", GetLastError());
    }

    WriteHookDiag("PipeServer started", 0);

    while (!g_stopping.load()) {
        HANDLE hPipe = CreateNamedPipeW(
            pipeName.c_str(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
            PIPE_UNLIMITED_INSTANCES,
            65536,
            65536,
            1000,
            pSA);

        if (hPipe == INVALID_HANDLE_VALUE) {
            DWORD err = GetLastError();
            WriteHookDiag("CreateNamedPipeW failed", err);
            if (pSA != nullptr && err == ERROR_ACCESS_DENIED) {
                pSA = nullptr;
                continue;
            }
            if (WaitForSingleObject(g_stopEvent, 200) == WAIT_OBJECT_0) break;
            continue;
        }

        OVERLAPPED ov = {};
        ov.hEvent = ioEvent;
        ResetEvent(ioEvent);
        BOOL connected = ConnectNamedPipe(hPipe, &ov);
        if (!connected) {
            DWORD err = GetLastError();
            if (err == ERROR_IO_PENDING) {
                HANDLE waits[2] = { ioEvent, g_stopEvent };
                DWORD wr = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
                if (wr == WAIT_OBJECT_0 + 1) {
                    CancelIo(hPipe);
                    CloseHandle(hPipe);
                    break;
                }
                DWORD dummy = 0;
                if (wr != WAIT_OBJECT_0 || !GetOverlappedResult(hPipe, &ov, &dummy, FALSE)) {
                    CloseHandle(hPipe);
                    continue;
                }
            } else if (err != ERROR_PIPE_CONNECTED) {
                CloseHandle(hPipe);
                continue;
            }
        }

        std::string reqLine;
        bool shouldExit = false;
        while (!g_stopping.load() && ReadPipeLineOverlapped(hPipe, ioEvent, reqLine)) {
            if (reqLine.empty()) continue;
            std::string resp = HandleCommand(reqLine, shouldExit);
            resp.push_back('\n');
            WritePipeAllOverlapped(hPipe, ioEvent, resp);
            if (shouldExit) break;
        }

        FlushFileBuffers(hPipe);
        DisconnectNamedPipe(hPipe);
        CloseHandle(hPipe);
        if (shouldExit) break;
    }

    CloseHandle(ioEvent);
    if (pSD) {
        LocalFree(pSD);
    }
    return 0;
}

static bool TryInstallOnTrayThread(HWND hTray) {
    if (!hTray || !IsWindow(hTray)) return false;
    if (GetWindowThreadProcessId(hTray, nullptr) != GetCurrentThreadId()) return false;

    bool expected = false;
    if (!g_installed.compare_exchange_strong(expected, true)) {
        return true;
    }

    EnsureMessagesRegistered();
    WriteHookDiag("TryInstallOnTrayThread entered", 0, true);

    HMODULE self = nullptr;
    if (g_loadedViaRemoteThread.load()) {
        // LoadLibraryW via CreateRemoteThread already holds refcount = 1
        self = g_dllModule;
    } else {
        if (!GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                reinterpret_cast<LPCWSTR>(&TryInstallOnTrayThread),
                &self)) {
            WriteHookDiag("GetModuleHandleExW failed", GetLastError());
            g_installed.store(false);
            return false;
        }
    }

    g_pinnedModule = self;
    g_hTrayWnd = hTray;
    g_stopping.store(false);
    g_unloadStarted.store(false);
    if (!g_stopEvent) {
        g_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    } else {
        ResetEvent(g_stopEvent);
    }

    if (SetWindowSubclass(hTray, &TraySubclassProc, SUBCLASS_ID, 0)) {
        g_pipeThread = CreateThread(nullptr, 0, PipeServerThreadProc, nullptr, 0, nullptr);
        if (!g_pipeThread) {
            WriteHookDiag("CreateThread(PipeServer) failed", GetLastError());
        } else {
            WriteHookDiag("SetWindowSubclass + PipeServer OK", 0);
        }
        return true;
    } else {
        DWORD err = GetLastError();
        WriteHookDiag("SetWindowSubclass failed", err);
        g_installed.store(false);
        g_hTrayWnd = nullptr;
        if (!g_loadedViaRemoteThread.load() && g_pinnedModule) {
            HMODULE toFree = g_pinnedModule;
            g_pinnedModule = nullptr;
            FreeLibrary(toFree);
        } else {
            g_pinnedModule = nullptr;
        }
        return false;
    }
}

} // namespace TrayHook

extern "C" LRESULT CALLBACK HookProc(int nCode, WPARAM, LPARAM) {
    using namespace TrayHook;
    if (nCode >= 0 && !g_installed.load()) {
        HWND hTray = FindWindowW(L"Shell_TrayWnd", nullptr);
        if (hTray) {
            TryInstallOnTrayThread(hTray);
        }
    }
    return CallNextHookEx(nullptr, nCode, 0, 0);
}

extern "C" LRESULT CALLBACK CallWndHookProc(int nCode, WPARAM, LPARAM) {
    using namespace TrayHook;
    if (nCode >= 0 && !g_installed.load()) {
        HWND hTray = FindWindowW(L"Shell_TrayWnd", nullptr);
        if (hTray) {
            TryInstallOnTrayThread(hTray);
        }
    }
    return CallNextHookEx(nullptr, nCode, 0, 0);
}

extern "C" DWORD WINAPI BootstrapRemoteThread(LPVOID) {
    using namespace TrayHook;
    if (g_installed.load()) return 0;

    g_loadedViaRemoteThread.store(true);
    WriteHookDiag("BootstrapRemoteThread started", 0, true);

    HWND hTray = FindWindowW(L"Shell_TrayWnd", nullptr);
    if (!hTray) {
        WriteHookDiag("BootstrapRemoteThread Shell_TrayWnd not found", GetLastError());
        return 1;
    }

    DWORD trayTid = GetWindowThreadProcessId(hTray, nullptr);
    if (trayTid == 0) {
        WriteHookDiag("BootstrapRemoteThread trayTid==0", GetLastError());
        return 2;
    }

    HHOOK hHook = SetWindowsHookExW(WH_CALLWNDPROC, &CallWndHookProc, g_dllModule, trayTid);
    if (!hHook) {
        DWORD err = GetLastError();
        WriteHookDiag("BootstrapRemoteThread WH_CALLWNDPROC failed", err);
        hHook = SetWindowsHookExW(WH_GETMESSAGE, &HookProc, g_dllModule, trayTid);
        if (!hHook) {
            WriteHookDiag("BootstrapRemoteThread WH_GETMESSAGE failed", GetLastError());
            return 3;
        }
    }

    DWORD_PTR res = 0;
    SendMessageTimeoutW(hTray, WM_NULL, 0, 0, SMTO_ABORTIFHUNG, 1500, &res);

    if (!g_installed.load()) {
        PostMessageW(hTray, WM_NULL, 0, 0);
        for (int i = 0; i < 20 && !g_installed.load(); ++i) {
            Sleep(50);
            SendMessageTimeoutW(hTray, WM_NULL, 0, 0, SMTO_ABORTIFHUNG, 500, &res);
        }
    }

    UnhookWindowsHookEx(hHook);
    if (!g_installed.load()) {
        WriteHookDiag("BootstrapRemoteThread install did not fire", 0);
        g_loadedViaRemoteThread.store(false);
        return 4;
    }
    return 0;
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID) {
    if (ul_reason_for_call == DLL_PROCESS_ATTACH) {
        TrayHook::g_dllModule = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}
