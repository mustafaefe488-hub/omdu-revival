// Minimal HTTP client over WinINet (already imported by SpitfireGame.exe, so no new DLL dependency).
#include "common.h"
#include <wininet.h>

int HttpRequest(const std::wstring& url, const char* method, const std::string& body, std::string* out, DWORD timeoutMs)
{
    if (out) out->clear();
    URL_COMPONENTSW uc = {};
    wchar_t host[256] = {}, path[2048] = {};
    uc.dwStructSize = sizeof uc;
    uc.lpszHostName = host; uc.dwHostNameLength = 255;
    uc.lpszUrlPath = path;  uc.dwUrlPathLength = 2047;
    if (!InternetCrackUrlW(url.c_str(), 0, 0, &uc))
    {
        Log("http: bad url %s", Narrow(url).c_str());
        return 0;
    }
    std::wstring object = path;
    // InternetCrackUrl puts the query into lpszExtraInfo only when asked; with no buffer it stays in the path.
    HINTERNET inet = InternetOpenW(L"omdu-hook", INTERNET_OPEN_TYPE_DIRECT, nullptr, nullptr, 0);
    if (!inet) return 0;
    InternetSetOptionW(inet, INTERNET_OPTION_CONNECT_TIMEOUT, &timeoutMs, sizeof timeoutMs);
    InternetSetOptionW(inet, INTERNET_OPTION_SEND_TIMEOUT, &timeoutMs, sizeof timeoutMs);
    InternetSetOptionW(inet, INTERNET_OPTION_RECEIVE_TIMEOUT, &timeoutMs, sizeof timeoutMs);
    int status = 0;
    HINTERNET conn = InternetConnectW(inet, host, uc.nPort, nullptr, nullptr, INTERNET_SERVICE_HTTP, 0, 0);
    if (conn)
    {
        DWORD flags = INTERNET_FLAG_RELOAD | INTERNET_FLAG_NO_CACHE_WRITE | INTERNET_FLAG_NO_COOKIES | INTERNET_FLAG_NO_UI | INTERNET_FLAG_PRAGMA_NOCACHE;
        if (uc.nScheme == INTERNET_SCHEME_HTTPS) flags |= INTERNET_FLAG_SECURE;
        HINTERNET req = HttpOpenRequestW(conn, Widen(method).c_str(), object.c_str(), nullptr, nullptr, nullptr, flags, 0);
        if (req)
        {
            const wchar_t* hdr = L"Content-Type: application/json\r\n";
            BOOL ok = HttpSendRequestW(req, body.empty() ? nullptr : hdr, body.empty() ? 0 : (DWORD)-1L,
                                       body.empty() ? nullptr : (void*)body.data(), (DWORD)body.size());
            if (ok)
            {
                DWORD code = 0, len = sizeof code;
                if (HttpQueryInfoW(req, HTTP_QUERY_STATUS_CODE | HTTP_QUERY_FLAG_NUMBER, &code, &len, nullptr)) status = (int)code;
                char buf[8192];
                DWORD got = 0;
                while (InternetReadFile(req, buf, sizeof buf, &got) && got > 0)
                    if (out && out->size() < (8u << 20)) out->append(buf, got);
            }
            else
            {
                Log("http: %s %s failed (error %lu)", method, Narrow(url).c_str(), GetLastError());
            }
            InternetCloseHandle(req);
        }
        InternetCloseHandle(conn);
    }
    InternetCloseHandle(inet);
    return status;
}
