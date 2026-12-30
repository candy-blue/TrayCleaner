#pragma once

#include <windows.h>
#include <cstdint>
#include <cwchar>
#include <string>
#include <vector>

namespace TrayHook {

inline const wchar_t* MSG_INIT_HOOK_NAME = L"TrayCleaner_InitHook";
inline const wchar_t* MSG_DISPATCH_NAME = L"TrayCleaner_Dispatch";

enum class DispatchOp : WPARAM {
    ApplyHidden  = 1,
    UnhideAll    = 2,
    Uninstall    = 3,
    SeedIcons    = 4,
    CheckToolbar = 5,
    ScanToolbar  = 6
};

inline std::wstring GetPipeName() {
    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    return L"\\\\.\\pipe\\TrayCleanerPipe_" + std::to_wstring(sessionId);
}

inline std::string WideToUtf8(const std::wstring& w) {
    if (w.empty()) return {};
    int len = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    if (len <= 0) return {};
    std::string out(static_cast<size_t>(len), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), out.data(), len, nullptr, nullptr);
    return out;
}

inline std::wstring Utf8ToWide(const std::string& s) {
    if (s.empty()) return {};
    int len = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    if (len <= 0) return {};
    std::wstring out(static_cast<size_t>(len), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), len);
    return out;
}

inline std::string GuidToString(const GUID& g) {
    char buf[64] = {};
    snprintf(buf, sizeof(buf),
        "%08lx-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x",
        g.Data1, g.Data2, g.Data3,
        g.Data4[0], g.Data4[1], g.Data4[2], g.Data4[3],
        g.Data4[4], g.Data4[5], g.Data4[6], g.Data4[7]);
    return buf;
}

inline bool StringToGuid(const std::string& s, GUID& out) {
    if (s.empty()) {
        out = {};
        return false;
    }
    std::wstring ws = Utf8ToWide(s);
    if (!ws.empty() && ws.front() != L'{') {
        ws = L"{" + ws + L"}";
    }
    return SUCCEEDED(CLSIDFromString(ws.c_str(), &out));
}

inline std::string JsonEscape(const std::string& input) {
    std::string out;
    out.reserve(input.size() + 16);
    for (unsigned char c : input) {
        switch (c) {
            case '\"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\b': out += "\\b"; break;
            case '\f': out += "\\f"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if (c < 0x20) {
                    char hex[8];
                    snprintf(hex, sizeof(hex), "\\u%04x", c);
                    out += hex;
                } else {
                    out.push_back(static_cast<char>(c));
                }
                break;
        }
    }
    return out;
}

inline std::string Base64Encode(const uint8_t* data, size_t len) {
    static const char kTable[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string out;
    out.reserve(((len + 2) / 3) * 4);
    for (size_t i = 0; i < len; i += 3) {
        uint32_t v = static_cast<uint32_t>(data[i]) << 16;
        if (i + 1 < len) v |= static_cast<uint32_t>(data[i + 1]) << 8;
        if (i + 2 < len) v |= static_cast<uint32_t>(data[i + 2]);
        out.push_back(kTable[(v >> 18) & 0x3F]);
        out.push_back(kTable[(v >> 12) & 0x3F]);
        out.push_back((i + 1 < len) ? kTable[(v >> 6) & 0x3F] : '=');
        out.push_back((i + 2 < len) ? kTable[v & 0x3F] : '=');
    }
    return out;
}

// Minimal JSON field extractors for simple flat/array-of-flat command objects.
inline void SkipWs(const std::string& s, size_t& pos) {
    while (pos < s.size() && (s[pos] == ' ' || s[pos] == '\t' || s[pos] == '\r' || s[pos] == '\n')) {
        ++pos;
    }
}

inline bool ParseJsonStringAt(const std::string& s, size_t& pos, std::string& out) {
    SkipWs(s, pos);
    if (pos >= s.size() || s[pos] != '"') return false;
    ++pos;
    out.clear();
    while (pos < s.size()) {
        char c = s[pos++];
        if (c == '"') return true;
        if (c == '\\' && pos < s.size()) {
            char esc = s[pos++];
            switch (esc) {
                case '"': out.push_back('"'); break;
                case '\\': out.push_back('\\'); break;
                case '/': out.push_back('/'); break;
                case 'b': out.push_back('\b'); break;
                case 'f': out.push_back('\f'); break;
                case 'n': out.push_back('\n'); break;
                case 'r': out.push_back('\r'); break;
                case 't': out.push_back('\t'); break;
                case 'u':
                    if (pos + 4 <= s.size()) {
                        unsigned int code = 0;
                        if (sscanf_s(s.c_str() + pos, "%4x", &code) == 1) {
                            pos += 4;
                            if (code < 0x80) {
                                out.push_back(static_cast<char>(code));
                            } else if (code < 0x800) {
                                out.push_back(static_cast<char>(0xC0 | (code >> 6)));
                                out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                            } else {
                                out.push_back(static_cast<char>(0xE0 | (code >> 12)));
                                out.push_back(static_cast<char>(0x80 | ((code >> 6) & 0x3F)));
                                out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                            }
                        } else {
                            return false;
                        }
                    } else {
                        return false;
                    }
                    break;
                default: out.push_back(esc); break;
            }
        } else {
            out.push_back(c);
        }
    }
    return false;
}

inline bool FindJsonFieldValueStart(const std::string& obj, const std::string& key, size_t& outPos) {
    std::string needle = "\"" + key + "\"";
    size_t search = 0;
    while (search < obj.size()) {
        size_t idx = obj.find(needle, search);
        if (idx == std::string::npos) return false;
        size_t p = idx + needle.size();
        SkipWs(obj, p);
        if (p < obj.size() && obj[p] == ':') {
            ++p;
            SkipWs(obj, p);
            outPos = p;
            return true;
        }
        search = idx + needle.size();
    }
    return false;
}

inline bool JsonGetString(const std::string& obj, const std::string& key, std::string& out) {
    size_t pos = 0;
    if (!FindJsonFieldValueStart(obj, key, pos)) return false;
    return ParseJsonStringAt(obj, pos, out);
}

inline bool JsonGetBool(const std::string& obj, const std::string& key, bool& out) {
    size_t pos = 0;
    if (!FindJsonFieldValueStart(obj, key, pos)) return false;
    if (obj.compare(pos, 4, "true") == 0) { out = true; return true; }
    if (obj.compare(pos, 5, "false") == 0) { out = false; return true; }
    return false;
}

inline bool JsonGetUInt64(const std::string& obj, const std::string& key, uint64_t& out) {
    size_t pos = 0;
    if (!FindJsonFieldValueStart(obj, key, pos)) return false;
    size_t end = pos;
    while (end < obj.size() && obj[end] >= '0' && obj[end] <= '9') ++end;
    if (end == pos) return false;
    out = _strtoui64(obj.c_str() + pos, nullptr, 10);
    return true;
}

inline bool JsonExtractObjectsInArray(const std::string& obj, const std::string& key, std::vector<std::string>& outItems) {
    outItems.clear();
    size_t pos = 0;
    if (!FindJsonFieldValueStart(obj, key, pos)) return false;
    if (pos >= obj.size() || obj[pos] != '[') return false;
    ++pos;
    while (pos < obj.size()) {
        SkipWs(obj, pos);
        if (pos >= obj.size() || obj[pos] == ']') break;
        if (obj[pos] == ',') { ++pos; continue; }
        if (obj[pos] != '{') break;
        size_t start = pos;
        int depth = 0;
        bool inStr = false;
        while (pos < obj.size()) {
            char c = obj[pos++];
            if (inStr) {
                if (c == '\\' && pos < obj.size()) { ++pos; }
                else if (c == '"') { inStr = false; }
            } else {
                if (c == '"') inStr = true;
                else if (c == '{') ++depth;
                else if (c == '}') {
                    --depth;
                    if (depth == 0) {
                        outItems.push_back(obj.substr(start, pos - start));
                        break;
                    }
                }
            }
        }
    }
    return true;
}

} // namespace TrayHook
