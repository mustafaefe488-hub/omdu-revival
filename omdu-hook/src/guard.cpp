// Fault guards: run a piece of hook code so that an access violation (or similar) inside it is caught,
// logged and turned into "this step failed" instead of crashing the game.
//
// mingw has no __try/__except, so this is done by hand: omdu_guarded_call (asm below) records the
// non-volatile registers and the stack pointer in a per-thread GuardFrame and calls the function. A
// vectored exception handler that sees a fault on a thread with an active GuardFrame restores those
// registers into the CONTEXT and resumes at omdu_guard_recover, which returns 0 to the caller. No
// unwinding happens: destructors of the aborted code do not run (small leaks are the price).
//
// Faults whose instruction is inside SpitfireGame.exe are never swallowed: game code keeps its own
// exception semantics. Detours (code entered from the game) start with an Unguard so an outer guard can
// never jump across game frames, and hook code calls game functions under Unguard for the same reason.
#include "common.h"
#include <cstring>
#include <cstddef>

struct GuardFrame
{
    uint64_t rbx, rbp, rsi, rdi, r12, r13, r14, r15;   // 0x00..0x38
    uint64_t rsp;                                      // 0x40: stack pointer at entry (points to the return address)
    uint64_t rip;                                      // 0x48: omdu_guard_recover
    M128A xmm[10];                                     // 0x50: xmm6..xmm15
    GuardFrame* prev;
    DWORD code;
    uint64_t faultIp, faultAddr;
};
static_assert(offsetof(GuardFrame, rsp) == 0x40 && offsetof(GuardFrame, rip) == 0x48 && offsetof(GuardFrame, xmm) == 0x50, "asm offsets");

extern "C" int omdu_guarded_call(void (*fn)(void*), void* arg, GuardFrame* frame);

// rcx = fn, rdx = arg, r8 = frame. Returns 1, or 0 when the VEH recovered from a fault.
asm(R"(
    .text
    .p2align 4
    .globl omdu_guarded_call
    .def omdu_guarded_call; .scl 2; .type 32; .endef
    .seh_proc omdu_guarded_call
omdu_guarded_call:
    movq %rbx, 0x00(%r8)
    movq %rbp, 0x08(%r8)
    movq %rsi, 0x10(%r8)
    movq %rdi, 0x18(%r8)
    movq %r12, 0x20(%r8)
    movq %r13, 0x28(%r8)
    movq %r14, 0x30(%r8)
    movq %r15, 0x38(%r8)
    movq %rsp, 0x40(%r8)
    leaq omdu_guard_recover(%rip), %rax
    movq %rax, 0x48(%r8)
    movups %xmm6,  0x50(%r8)
    movups %xmm7,  0x60(%r8)
    movups %xmm8,  0x70(%r8)
    movups %xmm9,  0x80(%r8)
    movups %xmm10, 0x90(%r8)
    movups %xmm11, 0xa0(%r8)
    movups %xmm12, 0xb0(%r8)
    movups %xmm13, 0xc0(%r8)
    movups %xmm14, 0xd0(%r8)
    movups %xmm15, 0xe0(%r8)
    subq $0x28, %rsp
    .seh_stackalloc 0x28
    .seh_endprologue
    movq %rcx, %rax
    movq %rdx, %rcx
    callq *%rax
    movl $1, %eax
    addq $0x28, %rsp
    retq
    .seh_endproc

    .p2align 4
    .globl omdu_guard_recover
omdu_guard_recover:
    xorl %eax, %eax
    retq
)");

static DWORD s_tls = TLS_OUT_OF_INDEXES;
static uintptr_t s_exeLo, s_exeHi, s_selfLo, s_selfHi;
static volatile LONG s_unguardedLogged;
static const char* volatile s_stage;   // breadcrumb: what the hook is doing right now (main thread)

static GuardFrame* Current() { return s_tls == TLS_OUT_OF_INDEXES ? nullptr : (GuardFrame*)TlsGetValue(s_tls); }
static void SetCurrent(GuardFrame* f) { if (s_tls != TLS_OUT_OF_INDEXES) TlsSetValue(s_tls, f); }

static bool IsFaultCode(DWORD c)
{
    return c == EXCEPTION_ACCESS_VIOLATION || c == EXCEPTION_IN_PAGE_ERROR || c == EXCEPTION_ILLEGAL_INSTRUCTION ||
           c == EXCEPTION_PRIV_INSTRUCTION || c == EXCEPTION_DATATYPE_MISALIGNMENT || c == EXCEPTION_INT_DIVIDE_BY_ZERO ||
           c == EXCEPTION_ARRAY_BOUNDS_EXCEEDED || c == STATUS_STACK_BUFFER_OVERRUN;
}

static LONG CALLBACK GuardVeh(EXCEPTION_POINTERS* ep)
{
    DWORD code = ep->ExceptionRecord->ExceptionCode;
    if (!IsFaultCode(code)) return EXCEPTION_CONTINUE_SEARCH;
    DWORD lastError = GetLastError();
    CONTEXT* c = ep->ContextRecord;
    uintptr_t ip = (uintptr_t)c->Rip;
    uint64_t addr = ep->ExceptionRecord->NumberParameters >= 2 ? ep->ExceptionRecord->ExceptionInformation[1] : 0;
    GuardFrame* f = Current();
    bool inExe = ip >= s_exeLo && ip < s_exeHi;
    if (f && !inExe)
    {
        f->code = code;
        f->faultIp = ip;
        f->faultAddr = addr;
        c->Rbx = f->rbx; c->Rbp = f->rbp; c->Rsi = f->rsi; c->Rdi = f->rdi;
        c->R12 = f->r12; c->R13 = f->r13; c->R14 = f->r14; c->R15 = f->r15;
        M128A* x = &c->Xmm6;
        for (int i = 0; i < 10; i++) x[i] = f->xmm[i];
        c->Rsp = f->rsp;
        c->Rip = f->rip;
        SetLastError(lastError);
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    // Not ours to recover: leave a note for the crash analysis (a few times only), then let it go on.
    bool inSelf = ip >= s_selfLo && ip < s_selfHi;
    const char* stage = s_stage;
    if ((inSelf || stage) && InterlockedIncrement(&s_unguardedLogged) <= 6)
    {
        HMODULE m = nullptr;
        char mod[MAX_PATH] = "?";
        if (GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCSTR)ip, &m) && m)
        {
            char path[MAX_PATH];
            DWORD n = GetModuleFileNameA(m, path, MAX_PATH);
            const char* b = path + n;
            while (b > path && b[-1] != '\\' && b[-1] != '/') b--;
            lstrcpynA(mod, b, MAX_PATH);
        }
        Log("fault: exception %#lx at %s+%#llx (address %#llx) during '%s'%s; not handled by the hook", code, mod,
            (unsigned long long)(ip - (uintptr_t)m), (unsigned long long)addr, stage ? stage : "-",
            inSelf ? " [hook code, unguarded]" : "");
    }
    SetLastError(lastError);
    return EXCEPTION_CONTINUE_SEARCH;
}

void GuardInit(HMODULE self)
{
    if (s_tls != TLS_OUT_OF_INDEXES) return;
    s_tls = TlsAlloc();
    auto range = [](HMODULE m, uintptr_t& lo, uintptr_t& hi) {
        auto* b = (uint8_t*)m;
        auto* nt = (IMAGE_NT_HEADERS64*)(b + ((IMAGE_DOS_HEADER*)b)->e_lfanew);
        lo = (uintptr_t)b;
        hi = lo + nt->OptionalHeader.SizeOfImage;
    };
    range(GetModuleHandleW(nullptr), s_exeLo, s_exeHi);
    range(self, s_selfLo, s_selfHi);
    if (!AddVectoredExceptionHandler(1, GuardVeh)) Log("guard: AddVectoredExceptionHandler failed");
}

bool Guarded(const char* what, void (*fn)(void*), void* arg)
{
    GuardFrame frame;
    memset(&frame, 0, sizeof frame);
    frame.prev = Current();
    SetCurrent(&frame);
    int ok = omdu_guarded_call(fn, arg, &frame);
    SetCurrent(frame.prev);
    if (!ok)
    {
        HMODULE m = nullptr;
        GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCSTR)frame.faultIp, &m);
        Log("guard: '%s' faulted (exception %#lx at %s+%#llx, address %#llx); step skipped", what, frame.code,
            m == (HMODULE)s_selfLo ? "hook" : m ? "module" : "?", (unsigned long long)(frame.faultIp - (uintptr_t)m),
            (unsigned long long)frame.faultAddr);
    }
    return ok != 0;
}

Unguard::Unguard() : saved(Current()) { SetCurrent(nullptr); }
Unguard::~Unguard() { SetCurrent((GuardFrame*)saved); }

const char* SetStage(const char* stage)
{
    const char* old = s_stage;
    s_stage = stage;
    return old;
}

bool Readable(const void* p, size_t n)
{
    if (!p || (uintptr_t)p < 0x10000 || (uintptr_t)p >= 0x7FFFFFFF0000ull) return false;
    const uint8_t* a = (const uint8_t*)p;
    const uint8_t* end = a + n;
    while (a < end)
    {
        MEMORY_BASIC_INFORMATION mbi;
        if (!VirtualQuery(a, &mbi, sizeof mbi) || mbi.State != MEM_COMMIT) return false;
        if (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) return false;
        a = (const uint8_t*)mbi.BaseAddress + mbi.RegionSize;
    }
    return true;
}

bool SafeCopy(void* dst, const void* src, size_t n)
{
    if (!src || (uintptr_t)src < 0x10000) return false;
    struct Ctx { void* d; const void* s; size_t n; } c{dst, src, n};
    GuardFrame frame;
    memset(&frame, 0, sizeof frame);
    frame.prev = Current();
    SetCurrent(&frame);
    int ok = omdu_guarded_call([](void* p) { auto* x = (Ctx*)p; memcpy(x->d, x->s, x->n); }, &c, &frame);
    SetCurrent(frame.prev);
    return ok != 0;   // quiet: callers log what they were reading
}
