// Log file next to the exe: Binaries\Win64\omdu_hook.log (truncated at each start, previous run kept as .old).
#include "common.h"
#include <cstdio>
#include <cstdarg>

static CRITICAL_SECTION s_lock;
static HANDLE s_file = INVALID_HANDLE_VALUE;

std::string Narrow(const std::wstring& w)
{
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), &s[0], n, nullptr, nullptr);
    return s;
}

std::wstring Widen(const std::string& s)
{
    if (s.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
    std::wstring w(n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), &w[0], n);
    return w;
}

void LogInit(HMODULE self)
{
    InitializeCriticalSection(&s_lock);
    wchar_t path[MAX_PATH * 2];
    DWORD n = GetModuleFileNameW(nullptr, path, MAX_PATH * 2);
    std::wstring dir(path, n);
    dir = dir.substr(0, dir.find_last_of(L"\\/") + 1);
    std::wstring file = dir + L"omdu_hook.log";
    // A second game instance on the same PC (host + client test) must not truncate the first one's log.
    if (GetFileAttributesW(file.c_str()) != INVALID_FILE_ATTRIBUTES &&
        !MoveFileExW(file.c_str(), (file + L".old").c_str(), MOVEFILE_REPLACE_EXISTING))
        file = dir + L"omdu_hook." + std::to_wstring(GetCurrentProcessId()) + L".log";
    s_file = CreateFileW(file.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    (void)self;
}

void Log(const char* fmt, ...)
{
    char buf[4096];
    SYSTEMTIME t;
    GetLocalTime(&t);
    int p = snprintf(buf, sizeof buf, "%02d:%02d:%02d.%03d [%5lu] ", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, GetCurrentThreadId());
    va_list ap;
    va_start(ap, fmt);
    int m = vsnprintf(buf + p, sizeof buf - p - 3, fmt, ap);
    va_end(ap);
    if (m < 0) m = 0;
    p += m;
    if (p > (int)sizeof buf - 3) p = sizeof buf - 3;
    buf[p++] = '\r';
    buf[p++] = '\n';
    if (s_file == INVALID_HANDLE_VALUE) return;
    EnterCriticalSection(&s_lock);
    DWORD w;
    WriteFile(s_file, buf, p, &w, nullptr);
    FlushFileBuffers(s_file);
    LeaveCriticalSection(&s_lock);
}
