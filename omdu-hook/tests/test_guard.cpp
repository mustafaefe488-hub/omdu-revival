// Guard self-test (wine): build as a DLL together with src/guard.cpp and src/log.cpp, run from a tiny exe.
//   tests/run_guard_test.sh
#include "../src/common.h"
#include <cstdio>
#include <cstring>

static volatile int* volatile s_bad = (int*)0x1900007ff4ull;

extern "C" __declspec(dllexport) int RunGuardTests()
{
    LogInit(nullptr);
    GuardInit(GetModuleHandleA("test_guard.dll"));
    int fails = 0;
    auto check = [&](bool c, const char* what) { printf("%s: %s\n", c ? "ok  " : "FAIL", what); if (!c) fails++; };

    char buf[16];
    check(!SafeCopy(buf, (void*)0x1900007ff4ull, 8), "SafeCopy from the crash address fails");
    check(SafeCopy(buf, "hello", 6) && !strcmp(buf, "hello"), "SafeCopy from good memory works");
    FString bad{(wchar_t*)0x1900007ff4ull, 25, 25};
    check(FStringToUtf8(&bad) == "<unreadable FString data>", "FStringToUtf8 on the crash FString");
    FString hdr; (void)hdr;
    check(FStringToUtf8((FString*)0x1900007ff4ull) == "<unreadable FString>", "FStringToUtf8 on an unreadable header");
    wchar_t w[] = L"PvE_TrainingGrounds.umap";
    FString good{w, 25, 25};
    check(FStringToUtf8(&good) == "PvE_TrainingGrounds.umap", "FStringToUtf8 on a good FString");

    volatile double d = 1.25; volatile int keep = 77;
    bool r = Guard("own-code fault", [&] { int v = *s_bad; printf("unreachable %d\n", v); });
    check(!r && d == 1.25 && keep == 77, "fault in hook code is recovered, state intact");
    int inner = 0;
    r = Guard("outer", [&] {
        bool ir = Guard("inner", [&] { inner = *s_bad; });
        inner = ir ? 1 : 2;
    });
    check(r && inner == 2, "nested guard: inner recovers, outer continues");
    r = Guard("no fault", [&] { inner = 5; });
    check(r && inner == 5, "guard without a fault returns true");
    for (int i = 0; i < 1000; i++) Guard("loop", [&] { inner = *s_bad; });
    check(true, "1000 recoveries in a row");
    check(Readable(w, sizeof w) && !Readable((void*)0x1900007ff4ull, 8), "Readable");
    // Unguard inside a guard: a fault with the guard suspended must not be swallowed (checked indirectly:
    // the TLS slot is restored afterwards so the next fault is recovered again).
    r = Guard("after unguard", [&] { { Unguard u; } inner = *s_bad; });
    check(!r, "guard restored after Unguard scope");
    printf("%d failure(s)\n", fails);
    return fails;
}
