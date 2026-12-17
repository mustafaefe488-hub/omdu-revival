// Stand-in for SpitfireGame.exe: imports X3DAudio1_7.dll like the game does and prints the command line
// that "WinMain" sees through its KERNEL32!GetCommandLineW import.
#include <windows.h>
#include <cstdio>
#include <cstdlib>
extern "C" __declspec(dllimport) void X3DAudioInitialize(UINT32, float, void*);
int main()
{
    wprintf(L"WINMAIN SEES: %ls\n", GetCommandLineW());
    unsigned char handle[20] = {};
    X3DAudioInitialize(3, 343.5f, handle);
    printf("X3DAudioInitialize ok, handle[0..3]=%02x%02x%02x%02x\n", handle[0], handle[1], handle[2], handle[3]);
    // TEST_HOLD_MS: stay alive like a running game (the hook's heartbeat thread calls /match/alive meanwhile).
    char hold[32] = {};
    if (GetEnvironmentVariableA("TEST_HOLD_MS", hold, sizeof hold)) Sleep((DWORD)atoi(hold));
    return 0;
}
