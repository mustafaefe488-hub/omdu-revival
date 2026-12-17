// Tiny JSON reader/writer, enough for the server's /match/config answer and the result report.
#pragma once
#include <string>
#include <vector>
#include <map>
#include <memory>
#include <cstdlib>
#include <cstdio>

struct JValue
{
    enum Type { Null, Bool, Number, String, Array, Object } type = Null;
    bool b = false;
    double n = 0;
    std::string s;
    std::vector<JValue> a;
    std::vector<std::pair<std::string, JValue>> o;

    const JValue& operator[](const char* key) const
    {
        static const JValue none;
        if (type != Object) return none;
        for (auto& kv : o)
            if (_stricmp(kv.first.c_str(), key) == 0) return kv.second;   // server is case-insensitive too
        return none;
    }
    const JValue& operator[](size_t i) const
    {
        static const JValue none;
        return type == Array && i < a.size() ? a[i] : none;
    }
    long long Int(long long def = 0) const
    {
        if (type == Number) return (long long)n;
        if (type == String && !s.empty()) return atoll(s.c_str());
        if (type == Bool) return b ? 1 : 0;
        return def;
    }
    std::string Str(const char* def = "") const
    {
        if (type == String) return s;
        if (type == Number) { char t[64]; snprintf(t, sizeof t, "%.0f", n); return t; }
        return def;
    }
    bool Truthy() const { return type == Bool ? b : type == Number ? n != 0 : type == String ? (s == "true" || s == "1") : false; }
};

class JParser
{
public:
    explicit JParser(const std::string& t) : p(t.c_str()), e(t.c_str() + t.size()) {}
    bool Parse(JValue& out) { ws(); if (!val(out, 0)) return false; ws(); return p == e; }

private:
    const char* p;
    const char* e;
    void ws() { while (p < e && (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n')) ++p; }
    bool lit(const char* l) { size_t n = strlen(l); if ((size_t)(e - p) < n || strncmp(p, l, n)) return false; p += n; return true; }
    static void utf8(std::string& s, unsigned c)
    {
        if (c < 0x80) s += (char)c;
        else if (c < 0x800) { s += (char)(0xC0 | (c >> 6)); s += (char)(0x80 | (c & 63)); }
        else if (c < 0x10000) { s += (char)(0xE0 | (c >> 12)); s += (char)(0x80 | ((c >> 6) & 63)); s += (char)(0x80 | (c & 63)); }
        else { s += (char)(0xF0 | (c >> 18)); s += (char)(0x80 | ((c >> 12) & 63)); s += (char)(0x80 | ((c >> 6) & 63)); s += (char)(0x80 | (c & 63)); }
    }
    bool hex4(unsigned& c)
    {
        if (e - p < 4) return false;
        c = 0;
        for (int i = 0; i < 4; i++)
        {
            char h = *p++;
            c <<= 4;
            if (h >= '0' && h <= '9') c |= h - '0';
            else if (h >= 'a' && h <= 'f') c |= h - 'a' + 10;
            else if (h >= 'A' && h <= 'F') c |= h - 'A' + 10;
            else return false;
        }
        return true;
    }
    bool str(std::string& s)
    {
        if (p >= e || *p != '"') return false;
        ++p;
        while (p < e && *p != '"')
        {
            if (*p == '\\')
            {
                if (++p >= e) return false;
                char c = *p++;
                switch (c)
                {
                case 'n': s += '\n'; break;
                case 't': s += '\t'; break;
                case 'r': s += '\r'; break;
                case 'b': s += '\b'; break;
                case 'f': s += '\f'; break;
                case 'u':
                {
                    unsigned u;
                    if (!hex4(u)) return false;
                    if (u >= 0xD800 && u < 0xDC00 && e - p >= 6 && p[0] == '\\' && p[1] == 'u')
                    {
                        p += 2;
                        unsigned lo;
                        if (!hex4(lo)) return false;
                        u = 0x10000 + ((u - 0xD800) << 10) + (lo - 0xDC00);
                    }
                    utf8(s, u);
                    break;
                }
                default: s += c;
                }
            }
            else s += *p++;
        }
        if (p >= e) return false;
        ++p;
        return true;
    }
    bool val(JValue& v, int depth)
    {
        if (depth > 64 || p >= e) return false;
        ws();
        char c = *p;
        if (c == '{')
        {
            v.type = JValue::Object; ++p; ws();
            if (p < e && *p == '}') { ++p; return true; }
            for (;;)
            {
                ws();
                std::string k;
                if (!str(k)) return false;
                ws();
                if (p >= e || *p != ':') return false;
                ++p;
                JValue child;
                if (!val(child, depth + 1)) return false;
                v.o.emplace_back(std::move(k), std::move(child));
                ws();
                if (p < e && *p == ',') { ++p; continue; }
                if (p < e && *p == '}') { ++p; return true; }
                return false;
            }
        }
        if (c == '[')
        {
            v.type = JValue::Array; ++p; ws();
            if (p < e && *p == ']') { ++p; return true; }
            for (;;)
            {
                JValue child;
                if (!val(child, depth + 1)) return false;
                v.a.push_back(std::move(child));
                ws();
                if (p < e && *p == ',') { ++p; continue; }
                if (p < e && *p == ']') { ++p; return true; }
                return false;
            }
        }
        if (c == '"') { v.type = JValue::String; return str(v.s); }
        if (lit("true")) { v.type = JValue::Bool; v.b = true; return true; }
        if (lit("false")) { v.type = JValue::Bool; v.b = false; return true; }
        if (lit("null")) { v.type = JValue::Null; return true; }
        char* end = nullptr;
        v.n = strtod(p, &end);
        if (end == p) return false;
        v.type = JValue::Number;
        p = end;
        return true;
    }
};

// Pure-ASCII output: non-ASCII is written as \uXXXX (UTF-16 units). The server's HTTP reader counts
// Content-Length in characters, so a multi-byte UTF-8 body (e.g. a Turkish player name) would stall it.
inline std::string JEscape(const std::string& s)
{
    std::string o = "\"";
    char t[16];
    for (size_t i = 0; i < s.size();)
    {
        unsigned char c = (unsigned char)s[i];
        unsigned cp = c, len = 1;
        if (c >= 0xF0 && i + 3 < s.size() + 0) { cp = ((c & 7u) << 18) | ((s[i + 1] & 63u) << 12) | ((s[i + 2] & 63u) << 6) | (s[i + 3] & 63u); len = 4; }
        else if (c >= 0xE0 && i + 2 < s.size()) { cp = ((c & 15u) << 12) | ((s[i + 1] & 63u) << 6) | (s[i + 2] & 63u); len = 3; }
        else if (c >= 0xC0 && i + 1 < s.size()) { cp = ((c & 31u) << 6) | (s[i + 1] & 63u); len = 2; }
        else if (c >= 0x80) cp = '?';
        i += len;
        if (cp == '"' || cp == '\\') { o += '\\'; o += (char)cp; }
        else if (cp < 0x20) { snprintf(t, sizeof t, "\\u%04x", cp); o += t; }
        else if (cp < 0x80) o += (char)cp;
        else if (cp < 0x10000) { snprintf(t, sizeof t, "\\u%04x", cp); o += t; }
        else
        {
            cp -= 0x10000;
            snprintf(t, sizeof t, "\\u%04x\\u%04x", 0xD800 + (cp >> 10), 0xDC00 + (cp & 0x3FF));
            o += t;
        }
    }
    return o + "\"";
}
