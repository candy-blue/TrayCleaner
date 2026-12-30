#pragma once

#include <windows.h>
#include <shellapi.h>
#include <cstdint>

namespace TrayHook {

constexpr uint32_t SHELLTRAY_SIGNATURE = 0x34753423u;
constexpr ULONG_PTR SHELLTRAY_COPYDATA_ID = 1u;

#pragma pack(push, 1)
struct NOTIFYICONDATA32W {
    uint32_t cbSize;
    uint32_t hWnd;
    uint32_t uID;
    uint32_t uFlags;
    uint32_t uCallbackMessage;
    uint32_t hIcon;
    wchar_t  szTip[128];
    uint32_t dwState;
    uint32_t dwStateMask;
    wchar_t  szInfo[256];
    uint32_t uVersionOrTimeout;
    wchar_t  szInfoTitle[64];
    uint32_t dwInfoFlags;
    GUID     guidItem;
    uint32_t hBalloonIcon;
};

struct SHELLTRAYDATA {
    uint32_t          dwSignature;
    uint32_t          dwMessage;
    NOTIFYICONDATA32W nid;
};
#pragma pack(pop)

static_assert(sizeof(GUID) == 16, "GUID must be 16 bytes");
static_assert(sizeof(NOTIFYICONDATA32W) == 956, "NOTIFYICONDATA32W must be 956 bytes");
static_assert(sizeof(SHELLTRAYDATA) == 964, "SHELLTRAYDATA must be 964 bytes");

constexpr uint32_t SHELLTRAY_EXT_SIZE = 1484u; // SHELLTRAYDATA + wchar_t[260] trailer on Win10/11
static_assert(SHELLTRAY_EXT_SIZE == sizeof(SHELLTRAYDATA) + 520u, "SHELLTRAY_EXT_SIZE must be 1484");

constexpr uint32_t NID32W_V1_SIZE = 152u; // szTip[64], no dwState
constexpr uint32_t NID32W_V2_SIZE = 936u; // through dwInfoFlags
constexpr uint32_t NID32W_V3_SIZE = 952u; // through guidItem
constexpr uint32_t NID32W_V4_SIZE = 956u; // through hBalloonIcon

inline HWND HandleFromU32(uint32_t value) {
    return reinterpret_cast<HWND>(static_cast<LONG_PTR>(static_cast<int32_t>(value)));
}

inline HICON IconFromU32(uint32_t value) {
    return reinterpret_cast<HICON>(static_cast<LONG_PTR>(static_cast<int32_t>(value)));
}

inline uint32_t HandleToU32(HANDLE handle) {
    return static_cast<uint32_t>(reinterpret_cast<uintptr_t>(handle) & 0xFFFFFFFFu);
}

inline bool IsZeroGuid(const GUID& g) {
    static const GUID zero = {};
    return memcmp(&g, &zero, sizeof(GUID)) == 0;
}

} // namespace TrayHook
