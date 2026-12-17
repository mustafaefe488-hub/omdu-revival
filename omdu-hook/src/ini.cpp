// Order-preserving UE3 ini editing that keeps the file's encoding (DefaultCharacterData.ini is UTF-16LE with
// BOM, DefaultGame.ini is ASCII). Same rules as the server's IniDoc (MatchGameFiles.cs), including the one-time
// "<file>.omdu-orig" backup.
#include "common.h"
#include <cwctype>

namespace
{
enum class Enc { Utf16, Utf8Bom, Ansi };

bool ReadAll(const std::wstring& path, std::string& out)
{
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz;
    GetFileSizeEx(h, &sz);
    out.resize((size_t)sz.QuadPart);
    DWORD got = 0;
    bool ok = out.empty() || (ReadFile(h, &out[0], (DWORD)out.size(), &got, nullptr) && got == out.size());
    CloseHandle(h);
    return ok;
}

bool WriteAll(const std::wstring& path, const std::string& data)
{
    std::wstring tmp = path + L".omdu-tmp";
    HANDLE h = CreateFileW(tmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD w = 0;
    bool ok = WriteFile(h, data.data(), (DWORD)data.size(), &w, nullptr) && w == data.size();
    CloseHandle(h);
    return ok && MoveFileExW(tmp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING);
}

std::wstring Decode(const std::string& raw, Enc& enc)
{
    if (raw.size() >= 2 && (uint8_t)raw[0] == 0xFF && (uint8_t)raw[1] == 0xFE)
    {
        enc = Enc::Utf16;
        return std::wstring((const wchar_t*)(raw.data() + 2), (raw.size() - 2) / 2);
    }
    if (raw.size() >= 3 && (uint8_t)raw[0] == 0xEF && (uint8_t)raw[1] == 0xBB && (uint8_t)raw[2] == 0xBF)
    {
        enc = Enc::Utf8Bom;
        return Widen(raw.substr(3));
    }
    enc = Enc::Ansi;
    std::wstring w;
    for (unsigned char c : raw) w += (wchar_t)c;   // latin-1 round trip
    return w;
}

std::string Encode(const std::wstring& text, Enc enc)
{
    if (enc == Enc::Utf16)
        return std::string("\xFF\xFE", 2) + std::string((const char*)text.data(), text.size() * 2);
    if (enc == Enc::Utf8Bom) return "\xEF\xBB\xBF" + Narrow(text);
    std::string s;
    for (wchar_t c : text) s += (char)(c < 256 ? c : '?');
    return s;
}

std::wstring Trim(const std::wstring& s)
{
    size_t a = 0, b = s.size();
    while (a < b && iswspace(s[a])) a++;
    while (b > a && iswspace(s[b - 1])) b--;
    return s.substr(a, b - a);
}

bool IEq(const std::wstring& a, const std::wstring& b) { return _wcsicmp(a.c_str(), b.c_str()) == 0; }

bool IsKey(const std::wstring& line, const std::wstring& key)
{
    std::wstring t = Trim(line);
    if (!t.empty() && (t[0] == L'+' || t[0] == L'-')) t = t.substr(1);
    size_t eq = t.find(L'=');
    return eq != std::wstring::npos && eq > 0 && IEq(Trim(t.substr(0, eq)), key);
}

struct Section { std::wstring name; bool header; std::vector<std::wstring> lines; };

bool IsNineDigitCharSection(const std::wstring& n)
{
    const std::wstring pre = L"RCharacterData_", post = L" RCharacterData";
    if (n.size() != pre.size() + 9 + post.size()) return false;
    if (n.compare(0, pre.size(), pre) || n.compare(n.size() - post.size(), post.size(), post)) return false;
    for (size_t i = pre.size(); i < pre.size() + 9; i++)
        if (!iswdigit(n[i])) return false;
    return true;
}
} // namespace

bool ApplyIniEdit(const std::wstring& path, const IniEdit& e)
{
    std::string raw;
    Enc enc = Enc::Ansi;
    bool exists = ReadAll(path, raw);
    std::wstring text = exists ? Decode(raw, enc) : std::wstring();

    std::vector<Section> secs;
    secs.push_back({L"", false, {}});
    size_t pos = 0;
    while (pos <= text.size())
    {
        size_t nl = text.find(L'\n', pos);
        std::wstring line = text.substr(pos, nl == std::wstring::npos ? std::wstring::npos : nl - pos);
        if (!line.empty() && line.back() == L'\r') line.pop_back();
        std::wstring t = Trim(line);
        if (t.size() >= 2 && t.front() == L'[' && t.back() == L']') secs.push_back({t.substr(1, t.size() - 2), true, {}});
        else secs.back().lines.push_back(line);
        if (nl == std::wstring::npos) break;
        pos = nl + 1;
    }

    auto find = [&](const std::wstring& name, bool create) -> Section* {
        for (auto& s : secs) if (s.header && IEq(s.name, name)) return &s;
        if (!create) return nullptr;
        secs.push_back({name, true, {}});
        return &secs.back();
    };

    if (e.removeNineDigitCharacterSections)
    {
        std::vector<Section> keep;
        for (auto& s : secs) if (!(s.header && IsNineDigitCharSection(s.name))) keep.push_back(s);
        secs.swap(keep);
    }
    for (auto& rs : e.replaceSections)
    {
        std::vector<Section> keep;
        for (auto& s : secs) if (!(s.header && IEq(s.name, rs.first))) keep.push_back(s);
        secs.swap(keep);
        secs.push_back({rs.first, true, rs.second});
    }
    for (auto& sk : e.setKeys)
    {
        Section* s = find(std::get<0>(sk), true);
        const std::wstring& key = std::get<1>(sk);
        int idx = -1;
        std::vector<std::wstring> keep;
        for (auto& l : s->lines)
        {
            if (IsKey(l, key)) { if (idx < 0) idx = (int)keep.size(); continue; }
            keep.push_back(l);
        }
        if (idx < 0)
        {
            idx = (int)keep.size();
            while (idx > 0 && Trim(keep[idx - 1]).empty()) idx--;   // before trailing blank lines
        }
        keep.insert(keep.begin() + idx, key + L"=" + std::get<2>(sk));
        s->lines.swap(keep);
    }
    for (auto& sl : e.setLists)
    {
        Section* s = find(std::get<0>(sl), true);
        const std::wstring& key = std::get<1>(sl);
        std::vector<std::wstring> keep;
        for (auto& l : s->lines) if (!IsKey(l, key)) keep.push_back(l);
        while (!keep.empty() && Trim(keep.back()).empty()) keep.pop_back();
        for (auto& v : std::get<2>(sl)) keep.push_back(key + L"=" + v);
        s->lines.swap(keep);
    }

    std::wstring out;
    for (auto& s : secs)
    {
        if (s.header) out += L"[" + s.name + L"]\r\n";
        auto lines = s.lines;
        while (!lines.empty() && Trim(lines.back()).empty()) lines.pop_back();
        for (auto& l : lines) out += l + L"\r\n";
        if (s.header || !lines.empty()) out += L"\r\n";
    }

    if (exists)
    {
        std::wstring bak = path + L".omdu-orig";
        if (GetFileAttributesW(bak.c_str()) == INVALID_FILE_ATTRIBUTES) CopyFileW(path.c_str(), bak.c_str(), TRUE);
    }
    bool ok = WriteAll(path, Encode(out, exists ? enc : Enc::Ansi));
    if (!ok) Log("ini: writing %s failed (error %lu)", Narrow(path).c_str(), GetLastError());
    return ok;
}
