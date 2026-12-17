// Pattern / string-anchor scanning over SpitfireGame.exe's sections.
#include "common.h"
#include <cstring>

Module gExe;

void ScanInit()
{
    auto* base = (uint8_t*)GetModuleHandleW(nullptr);
    auto* dos = (IMAGE_DOS_HEADER*)base;
    auto* nt = (IMAGE_NT_HEADERS64*)(base + dos->e_lfanew);
    gExe.base = base;
    gExe.size = nt->OptionalHeader.SizeOfImage;
    gExe.timeDateStamp = nt->FileHeader.TimeDateStamp;
    auto* sec = IMAGE_FIRST_SECTION(nt);
    for (int i = 0; i < nt->FileHeader.NumberOfSections; i++, sec++)
    {
        char name[9] = {};
        memcpy(name, sec->Name, 8);
        uint8_t* p = base + sec->VirtualAddress;
        uint32_t n = sec->Misc.VirtualSize;
        if (!strcmp(name, ".text")) { gExe.text = p; gExe.textSize = n; }
        else if (!strcmp(name, ".rdata")) { gExe.rdata = p; gExe.rdataSize = n; }
        else if (!strcmp(name, ".data")) { gExe.data = p; gExe.dataSize = n; }
    }
}

uint32_t Rva(const void* p) { return p ? (uint32_t)((const uint8_t*)p - gExe.base) : 0; }

static bool ParsePattern(const char* pat, std::vector<int>& out)
{
    out.clear();
    for (const char* p = pat; *p;)
    {
        while (*p == ' ') ++p;
        if (!*p) break;
        if (p[0] == '?') { out.push_back(-1); p += (p[1] == '?') ? 2 : 1; continue; }
        char h[3] = {p[0], p[1], 0};
        char* end;
        long v = strtol(h, &end, 16);
        if (end != h + 2) return false;
        out.push_back((int)v);
        p += 2;
    }
    return !out.empty();
}

std::vector<uint8_t*> FindPattern(const char* pattern, size_t max)
{
    std::vector<uint8_t*> hits;
    std::vector<int> pat;
    if (!ParsePattern(pattern, pat) || !gExe.text) return hits;
    // first fixed byte as anchor for memchr
    size_t anchor = 0;
    while (anchor < pat.size() && pat[anchor] < 0) ++anchor;
    if (anchor == pat.size()) return hits;
    uint8_t* p = gExe.text;
    uint8_t* end = gExe.text + gExe.textSize - pat.size();
    while (p <= end)
    {
        auto* a = (uint8_t*)memchr(p + anchor, pat[anchor], end - p + 1);
        if (!a) break;
        uint8_t* s = a - anchor;
        bool ok = true;
        for (size_t i = 0; i < pat.size(); i++)
            if (pat[i] >= 0 && s[i] != (uint8_t)pat[i]) { ok = false; break; }
        if (ok)
        {
            hits.push_back(s);
            if (hits.size() >= max) break;
        }
        p = s + 1;
    }
    return hits;
}

uint8_t* FindUniquePattern(const char* name, const char* pattern)
{
    auto hits = FindPattern(pattern, 4);
    if (hits.size() != 1)
    {
        Log("scan: %s: %zu matches (want 1)", name, hits.size());
        return nullptr;
    }
    return hits[0];
}

static uint8_t* FindBytes(uint8_t* hay, size_t hayLen, const void* needle, size_t n, size_t align)
{
    if (!hay || hayLen < n) return nullptr;
    for (size_t i = 0; i + n <= hayLen; i += align)
        if (!memcmp(hay + i, needle, n)) return hay + i;
    return nullptr;
}

uint8_t* FindWideString(const wchar_t* s)
{
    size_t n = (wcslen(s) + 1) * 2;
    // UE3 TEXT() literals are 2-byte aligned; check the preceding char is NUL too (start of string).
    for (uint8_t* p = gExe.rdata; p && p + n <= gExe.rdata + gExe.rdataSize; p += 2)
    {
        p = FindBytes(p, gExe.rdata + gExe.rdataSize - p, s, n, 2);
        if (!p) return nullptr;
        if (p == gExe.rdata || (p[-1] == 0 && p[-2] == 0)) return p;
    }
    return nullptr;
}

uint8_t* FindAnsiString(const char* s)
{
    size_t n = strlen(s) + 1;
    for (uint8_t* p = gExe.rdata; p && p + n <= gExe.rdata + gExe.rdataSize; p += 1)
    {
        p = FindBytes(p, gExe.rdata + gExe.rdataSize - p, s, n, 1);
        if (!p) return nullptr;
        if (p == gExe.rdata || p[-1] == 0) return p;
    }
    return nullptr;
}

uint8_t* RipTarget(uint8_t* insn, int dispOffset, int insnLen)
{
    int32_t d;
    memcpy(&d, insn + dispOffset, 4);
    return insn + insnLen + d;
}

uint8_t* CallTarget(uint8_t* e8) { return RipTarget(e8, 1, 5); }

std::vector<uint8_t*> FindRipRefs(uint8_t* target, size_t max)
{
    std::vector<uint8_t*> out;
    if (!target) return out;
    // Any instruction whose last 4 bytes are a rip-relative disp32 to target: check every position.
    for (uint8_t* p = gExe.text; p + 4 <= gExe.text + gExe.textSize; ++p)
    {
        int32_t d;
        memcpy(&d, p, 4);
        if (p + 4 + d == target)
        {
            out.push_back(p);   // address of the disp32
            if (out.size() >= max) break;
        }
    }
    return out;
}

uint8_t* FunctionStart(uint8_t* p)
{
    DWORD64 imageBase = 0;
    auto* rf = RtlLookupFunctionEntry((DWORD64)p, &imageBase, nullptr);
    if (!rf) return nullptr;
    // Chained unwind info: walk to the primary entry.
    auto* base = (uint8_t*)imageBase;
    for (int guard = 0; guard < 32; guard++)
    {
        uint8_t* ui = base + rf->UnwindData;
        uint8_t flags = ui[0] >> 3;
        if (!(flags & 0x4 /*UNW_FLAG_CHAININFO*/)) break;
        uint8_t codes = ui[2];
        auto* chained = (RUNTIME_FUNCTION*)(ui + 4 + ((codes + 1) & ~1) * 2);
        rf = chained;
    }
    return base + rf->BeginAddress;
}
