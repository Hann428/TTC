// SPDX-License-Identifier: GPL-3.0-or-later
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <tlhelp32.h>
#include <cstdint>
#include <cstdio>
#include <cstring>

namespace {

constexpr uint32_t VG_MAGIC = 0x434C5648u; // 'CLVH'
constexpr uint32_t VG_VERSION = 1u;
constexpr int VG_MAX_SLOTS = 4;
constexpr int VG_MAX_GUARDS = 8;

constexpr uint32_t VG_STATUS_VEH_INSTALLED = 1u << 0;
constexpr uint32_t VG_STATUS_LEASE_EXPIRED = 1u << 1;
constexpr uint32_t VG_STATUS_DEBUGGER_CONFLICT = 1u << 2;
constexpr uint32_t VG_STATUS_HOST_DEAD = 1u << 3;
constexpr uint32_t VG_STATUS_STOPPED = 1u << 4;
constexpr uint32_t VG_STATUS_DR_APPLY_FAILED = 1u << 5;
constexpr uint32_t VG_STATUS_UNSAFE_LEAK = 1u << 6;
constexpr uint32_t VG_STATUS_STOP_REQUESTED = 1u << 7;
constexpr uint8_t VG_WATCH_OBSERVE_ONLY = 0x80u;
constexpr uint8_t VG_WATCH_ACCESS_RW = 0x40u;

#pragma pack(push, 8)
struct VehGuardPrecheck {
    uint64_t address;
    uint8_t size;
    uint8_t reserved[7];
    uint8_t expected[8];
};

struct VehGuardSlot {
    volatile uint64_t address;
    uint8_t size;
    uint8_t watchSize;
    uint8_t guardCount;
    volatile uint8_t disarmedByGuard;
    volatile LONG generation;
    uint8_t targetBytes[8];
    volatile int64_t interceptCount;
    volatile uint64_t lastWriterRip;
    VehGuardPrecheck guards[VG_MAX_GUARDS];
};

struct VehGuardSharedState {
    uint32_t magic;
    uint32_t version;
    volatile LONG armedMask;
    volatile LONG configEpoch;
    volatile LONG64 hostProcessHandle;
    volatile uint64_t leaseDeadlineTick64;
    volatile LONG statusFlags;
    volatile LONG activeThreadCount;
    volatile LONG appliedEpoch;
    volatile LONG diagSnapThreads;
    volatile LONG diagOpenFail;
    volatile LONG diagSuspendFail;
    volatile LONG diagLastError;
    volatile LONG diagWantMask;
    VehGuardSlot slots[VG_MAX_SLOTS];
};
#pragma pack(pop)

static_assert(sizeof(VehGuardPrecheck) == 24, "VehGuardPrecheck layout mismatch");
static_assert(sizeof(VehGuardSlot) == 232, "VehGuardSlot layout mismatch");
static_assert(sizeof(VehGuardSharedState) == 992, "VehGuardSharedState layout mismatch");

VehGuardSharedState* g_shared = nullptr;
HANDLE g_mapping = nullptr;
PVOID g_vehHandle = nullptr;
HANDLE g_workerThread = nullptr;
HANDLE g_writerThread = nullptr;
DWORD g_workerTid = 0;
DWORD g_writerTid = 0;
HANDLE g_reapplyEvent = nullptr;
HANDLE g_writeReqEvent = nullptr;
HANDLE g_writeDoneEvent = nullptr;
CRITICAL_SECTION g_vehLock{};
bool g_vehLockInit = false;
HMODULE g_selfModule = nullptr;

volatile LONG g_stopFlag = 0;
volatile LONG g_processDetaching = 0;
volatile LONG g_inFlightVeh = 0;
volatile LONG g_pendingSlot = -1;
volatile LONG g_writeReqSeq = 0;
volatile LONG g_writeAckSeq = 0;

constexpr uint32_t TID_RING_SIZE = 256;
volatile DWORD g_tidRing[TID_RING_SIZE]{};
volatile LONG g_tidHead = 0;

uint64_t g_ownedAddr[VG_MAX_SLOTS]{};
uint8_t g_ownedSize[VG_MAX_SLOTS]{};
uint32_t g_appliedOwnedMask = 0;
volatile LONG g_vehOwnedMask = 0;

int LenEncoding(uint8_t size) {
    switch (size) {
    case 1: return 0; // 00 = 1 byte
    case 2: return 1; // 01 = 2 bytes
    case 4: return 3; // 11 = 4 bytes
    case 8: return 2; // 10 = 8 bytes (Intel SDM Vol 3B)
    default: return -1;
    }
}

bool ValidAlignedWatch(uint64_t addr, uint8_t size, uint8_t watchSize) {
    uint8_t rawWs = static_cast<uint8_t>(watchSize & 0x3Fu);
    uint8_t ws = rawWs ? rawWs : size;
    return addr >= 0x10000ULL && addr < 0x00007FFFFFFFFFFFULL
        && (size == 1 || size == 2 || size == 4 || size == 8)
        && (ws == 1 || ws == 2 || ws == 4 || ws == 8)
        && ((addr & static_cast<uint64_t>(ws - 1)) == 0);
}

enum class RestoreOutcome {
    Restored,
    TransientSkip,
    GuardFailed
};

RestoreOutcome CheckAllGuardsAndRestore(int slotIdx, int& failedGuard) {
    failedGuard = -1;
    if (!g_shared || slotIdx < 0 || slotIdx >= VG_MAX_SLOTS) return RestoreOutcome::GuardFailed;
    VehGuardSlot& slot = g_shared->slots[slotIdx];

    uint64_t addr = 0;
    uint8_t size = 0;
    uint8_t watchSize = 0;
    int guardCount = 0;
    uint8_t targetBytes[8]{};
    VehGuardPrecheck localGuards[VG_MAX_GUARDS]{};

    bool snapOk = false;
    for (int attempt = 0; attempt < 8; ++attempt) {
        LONG gen1 = InterlockedCompareExchange(&slot.generation, 0, 0);
        if ((gen1 & 1L) != 0) {
            YieldProcessor();
            continue;
        }
        MemoryBarrier();
        addr = slot.address;
        size = slot.size;
        watchSize = slot.watchSize;
        uint8_t rawGc = slot.guardCount;
        guardCount = rawGc <= VG_MAX_GUARDS ? static_cast<int>(rawGc) : VG_MAX_GUARDS;
        std::memcpy(targetBytes, slot.targetBytes, 8);
        for (int g = 0; g < guardCount; ++g) {
            localGuards[g] = slot.guards[g];
        }
        MemoryBarrier();
        LONG gen2 = InterlockedCompareExchange(&slot.generation, 0, 0);
        if (gen1 == gen2 && (gen2 & 1L) == 0) {
            snapOk = true;
            break;
        }
        YieldProcessor();
    }
    if (!snapOk) return RestoreOutcome::TransientSkip;
    if (!ValidAlignedWatch(addr, size, watchSize)) return RestoreOutcome::GuardFailed;

    bool ok = true;
    __try {
        for (int g = 0; g < guardCount; ++g) {
            const VehGuardPrecheck& chk = localGuards[g];
            if (chk.address < 0x10000ULL || chk.size == 0 || chk.size > 8) {
                failedGuard = g;
                ok = false;
                break;
            }
            const volatile uint8_t* p = reinterpret_cast<const volatile uint8_t*>(static_cast<uintptr_t>(chk.address));
            for (uint8_t b = 0; b < chk.size; ++b) {
                if (p[b] != chk.expected[b]) {
                    failedGuard = g;
                    ok = false;
                    break;
                }
            }
            if (!ok) break;
        }
        const bool observeOnly = (watchSize & VG_WATCH_OBSERVE_ONLY) != 0;
        if (ok && !observeOnly) {
            void* dst = reinterpret_cast<void*>(static_cast<uintptr_t>(addr));
            if (size == 1) {
                *reinterpret_cast<volatile uint8_t*>(dst) = targetBytes[0];
            } else if (size == 2) {
                uint16_t v = 0;
                std::memcpy(&v, targetBytes, 2);
                *reinterpret_cast<volatile uint16_t*>(dst) = v;
            } else if (size == 4) {
                uint32_t v = 0;
                std::memcpy(&v, targetBytes, 4);
                *reinterpret_cast<volatile uint32_t*>(dst) = v;
            } else if (size == 8) {
                uint64_t v = 0;
                std::memcpy(&v, targetBytes, 8);
                *reinterpret_cast<volatile uint64_t*>(dst) = v;
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        ok = false;
    }
    return ok ? RestoreOutcome::Restored : RestoreOutcome::GuardFailed;
}

DWORD WINAPI WriterProc(LPVOID) {
    while (InterlockedCompareExchange(&g_stopFlag, 0, 0) == 0) {
        DWORD wait = WaitForSingleObject(g_writeReqEvent, 100);
        if (wait != WAIT_OBJECT_0) continue;
        if (InterlockedCompareExchange(&g_stopFlag, 0, 0) != 0) break;

        LONG seq = InterlockedCompareExchange(&g_writeReqSeq, 0, 0);
        LONG s = InterlockedCompareExchange(&g_pendingSlot, -1, -1);
        if (s >= 0 && s < VG_MAX_SLOTS && g_shared) {
            LONG mask = InterlockedCompareExchange(&g_shared->armedMask, 0, 0);
            if ((mask & (1L << s)) != 0) {
                int failedGuard = -1;
                RestoreOutcome outcome = CheckAllGuardsAndRestore(static_cast<int>(s), failedGuard);
                if (outcome == RestoreOutcome::Restored) {
                    InterlockedIncrement64(&g_shared->slots[s].interceptCount);
                } else if (outcome == RestoreOutcome::GuardFailed) {
                    InterlockedAnd(&g_shared->armedMask, ~(1L << s));
                    g_shared->slots[s].disarmedByGuard = static_cast<uint8_t>(failedGuard >= 0 ? (2 + failedGuard) : 1);
                    if (g_reapplyEvent) SetEvent(g_reapplyEvent);
                }
            }
        }
        InterlockedExchange(&g_writeAckSeq, seq);
        if (g_writeDoneEvent) SetEvent(g_writeDoneEvent);
    }
    return 0;
}

LONG CALLBACK VehHandler(PEXCEPTION_POINTERS ex) {
    InterlockedIncrement(&g_inFlightVeh);
    LONG action = EXCEPTION_CONTINUE_SEARCH;

    if (ex && ex->ExceptionRecord && ex->ContextRecord && g_shared
        && InterlockedCompareExchange(&g_stopFlag, 0, 0) == 0
        && ex->ExceptionRecord->ExceptionCode == STATUS_SINGLE_STEP) {

        const DWORD currentTid = GetCurrentThreadId();
        if (currentTid != g_workerTid && currentTid != g_writerTid) {
            uint64_t dr6 = ex->ContextRecord->Dr6;
            uint32_t owned = static_cast<uint32_t>(InterlockedCompareExchange(&g_vehOwnedMask, 0, 0));
            uint32_t ownedHits = static_cast<uint32_t>(dr6 & 0x0FULL) & owned;
            if (ownedHits != 0) {
                ex->ContextRecord->Dr6 &= ~static_cast<uint64_t>(ownedHits);
                LONG armed = InterlockedCompareExchange(&g_shared->armedMask, 0, 0);
                uint32_t matched = ownedHits & static_cast<uint32_t>(armed);
                if (matched != 0) {
                    EnterCriticalSection(&g_vehLock);
                    for (int s = 0; s < VG_MAX_SLOTS; ++s) {
                        if ((matched & (1u << s)) == 0) continue;
                        g_shared->slots[s].lastWriterRip = ex->ContextRecord->Rip;
                        if (g_writeDoneEvent) ResetEvent(g_writeDoneEvent);
                        InterlockedExchange(&g_pendingSlot, s);
                        LONG seq = InterlockedIncrement(&g_writeReqSeq);
                        if (g_writeReqEvent) SetEvent(g_writeReqEvent);

                        for (int spin = 0; spin < 256 && InterlockedCompareExchange(&g_writeAckSeq, 0, 0) != seq; ++spin) {
                            YieldProcessor();
                        }
                        if (InterlockedCompareExchange(&g_writeAckSeq, 0, 0) != seq && g_writeDoneEvent) {
                            WaitForSingleObject(g_writeDoneEvent, 50);
                        }
                    }
                    LeaveCriticalSection(&g_vehLock);
                }
                action = EXCEPTION_CONTINUE_EXECUTION;
            }
        }
    }

    InterlockedDecrement(&g_inFlightVeh);
    return action;
}

uint64_t GetSlotDr(const CONTEXT& ctx, int s) {
    switch (s) {
    case 0: return ctx.Dr0;
    case 1: return ctx.Dr1;
    case 2: return ctx.Dr2;
    case 3: return ctx.Dr3;
    default: return 0;
    }
}

void SetSlotDr(CONTEXT& ctx, int s, uint64_t addr) {
    switch (s) {
    case 0: ctx.Dr0 = addr; break;
    case 1: ctx.Dr1 = addr; break;
    case 2: ctx.Dr2 = addr; break;
    case 3: ctx.Dr3 = addr; break;
    default: break;
    }
}

struct ApplyDiag {
    LONG snapThreads = 0;
    LONG openFail = 0;
    LONG suspendFail = 0;
    LONG lastError = 0;
};

bool ApplyDebugStateToThread(DWORD tid, const uint64_t* targetAddr, const uint8_t* targetSize, uint32_t targetMask, bool& foreignConflict, bool& applyFailed, ApplyDiag& diag) {
    if (tid == g_workerTid || tid == g_writerTid) return false;
    HANDLE th = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_SET_CONTEXT, FALSE, tid);
    if (!th) {
        ++diag.openFail;
        diag.lastError = static_cast<LONG>(GetLastError());
        return false;
    }

    bool applied = false;
    if (g_shared) InterlockedExchange(&g_shared->diagWantMask, (6 << 16) | static_cast<LONG>(targetMask));
    if (SuspendThread(th) != static_cast<DWORD>(-1)) {
        CONTEXT ctx{};
        ctx.ContextFlags = CONTEXT_DEBUG_REGISTERS;
        if (g_shared) InterlockedExchange(&g_shared->diagWantMask, (7 << 16) | static_cast<LONG>(targetMask));
        if (GetThreadContext(th, &ctx)) {
            bool dirty = false;
            uint64_t newDr7 = ctx.Dr7;

            for (int s = 0; s < VG_MAX_SLOTS; ++s) {
                const uint64_t enableBit = 1ULL << (s * 2);
                const uint64_t rwLenMask = 0xFULL << (16 + s * 4);
                const bool want = (targetMask & (1u << s)) != 0;
                const bool weOwned = (g_appliedOwnedMask & (1u << s)) != 0;
                const bool currentlySet = (newDr7 & enableBit) != 0;
                const uint64_t existingAddr = GetSlotDr(ctx, s);

                if (want) {
                    if (currentlySet && (!weOwned || existingAddr != g_ownedAddr[s]) && existingAddr != targetAddr[s]) {
                        foreignConflict = true;
                        continue;
                    }
                    bool wantRw = (targetSize[s] & VG_WATCH_ACCESS_RW) != 0;
                    int lenBits = LenEncoding(static_cast<uint8_t>(targetSize[s] & 0x3Fu));
                    if (lenBits < 0) continue;
                    uint64_t rwBits = wantRw ? 0x3ULL : 0x1ULL;
                    uint64_t desiredCtrl = ((rwBits | (static_cast<uint64_t>(lenBits) << 2)) << (16 + s * 4));
                    if (!currentlySet || existingAddr != targetAddr[s] || (newDr7 & rwLenMask) != desiredCtrl) {
                        SetSlotDr(ctx, s, targetAddr[s]);
                        newDr7 = (newDr7 & ~rwLenMask) | desiredCtrl | enableBit;
                        dirty = true;
                    }
                    applied = true;
                } else if (weOwned) {
                    if (currentlySet && existingAddr == g_ownedAddr[s]) {
                        SetSlotDr(ctx, s, 0);
                        newDr7 &= ~(enableBit | rwLenMask);
                        dirty = true;
                    }
                }
            }

            if (dirty) {
                ctx.Dr7 = newDr7;
                ctx.Dr6 = 0;
                if (g_shared) InterlockedExchange(&g_shared->diagWantMask, (8 << 16) | static_cast<LONG>(targetMask));
                if (!SetThreadContext(th, &ctx)) {
                    applyFailed = true;
                    applied = false;
                    diag.lastError = static_cast<LONG>(GetLastError());
                }
            }
        } else {
            applyFailed = true;
            diag.lastError = static_cast<LONG>(GetLastError());
        }
        if (g_shared) InterlockedExchange(&g_shared->diagWantMask, (9 << 16) | static_cast<LONG>(targetMask));
        ResumeThread(th);
    } else {
        ++diag.suspendFail;
        diag.lastError = static_cast<LONG>(GetLastError());
    }
    CloseHandle(th);
    return applied;
}

void ApplyAllThreads(const uint64_t* targetAddr, const uint8_t* targetSize, uint32_t targetMask, bool& foreignConflict, bool& applyFailed, LONG* appliedOut = nullptr, bool* incompleteOut = nullptr) {
    ApplyDiag diag{};
    InterlockedOr(&g_vehOwnedMask, static_cast<LONG>(targetMask));
    if (g_shared) InterlockedExchange(&g_shared->diagWantMask, (4 << 16) | (g_shared->diagWantMask & 0xFF00) | (static_cast<LONG>(targetMask) & 0xFF));
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snap == INVALID_HANDLE_VALUE) {
        applyFailed = true;
        if (incompleteOut) *incompleteOut = true;
        if (g_shared) {
            InterlockedExchange(&g_shared->diagSnapThreads, -1);
            InterlockedExchange(&g_shared->diagLastError, static_cast<LONG>(GetLastError()));
            InterlockedExchange(&g_shared->diagWantMask, static_cast<LONG>(targetMask));
        }
        return;
    }
    const DWORD pid = GetCurrentProcessId();
    THREADENTRY32 te{};
    te.dwSize = sizeof(te);
    LONG count = 0;
    if (Thread32First(snap, &te)) {
        do {
            if (te.th32OwnerProcessID == pid) {
                ++diag.snapThreads;
                if (ApplyDebugStateToThread(te.th32ThreadID, targetAddr, targetSize, targetMask, foreignConflict, applyFailed, diag)) {
                    ++count;
                }
            }
        } while (Thread32Next(snap, &te));
    }
    CloseHandle(snap);
    if (g_shared) {
        InterlockedExchange(&g_shared->activeThreadCount, count);
        InterlockedExchange(&g_shared->diagSnapThreads, diag.snapThreads);
        InterlockedExchange(&g_shared->diagOpenFail, diag.openFail);
        InterlockedExchange(&g_shared->diagSuspendFail, diag.suspendFail);
        InterlockedExchange(&g_shared->diagLastError, diag.lastError);
        InterlockedExchange(&g_shared->diagWantMask, (10 << 16) | (g_shared->diagWantMask & 0xFF00) | (static_cast<LONG>(targetMask) & 0xFF));
    }
    // If any thread could not be opened/suspended/updated during a disarm, retain previously owned
    // VEH ownership bits so stray STATUS_SINGLE_STEP exceptions are still swallowed instead of crashing the target.
    const bool incomplete = applyFailed || diag.openFail > 0 || diag.suspendFail > 0;
    if (incompleteOut) *incompleteOut = incomplete;
    const uint32_t retainedCleared = incomplete ? (g_appliedOwnedMask & ~targetMask) : 0u;
    const uint32_t nextOwned = targetMask | retainedCleared;
    g_appliedOwnedMask = nextOwned;
    InterlockedExchange(&g_vehOwnedMask, static_cast<LONG>(nextOwned));
    for (int s = 0; s < VG_MAX_SLOTS; ++s) {
        if (targetMask & (1u << s)) {
            g_ownedAddr[s] = targetAddr[s];
            g_ownedSize[s] = targetSize[s];
        } else if ((retainedCleared & (1u << s)) == 0) {
            g_ownedAddr[s] = 0;
            g_ownedSize[s] = 0;
        }
    }
    if (appliedOut) *appliedOut = count;
}

DWORD SelfUnloadOrReturn() {
    if (InterlockedCompareExchange(&g_processDetaching, 0, 0) == 0 && g_selfModule) {
        HMODULE self = g_selfModule;
        if (g_workerThread) {
            CloseHandle(g_workerThread);
            g_workerThread = nullptr;
        }
        FreeLibraryAndExitThread(self, 0);
    }
    return 0;
}

DWORD WINAPI WorkerProc(LPVOID) {
    wchar_t mapName[64]{};
    swprintf_s(mapName, L"Local\\CheatL_VehGuard_%lu", GetCurrentProcessId());
    g_mapping = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, mapName);
    if (!g_mapping) return SelfUnloadOrReturn();

    g_shared = static_cast<VehGuardSharedState*>(
        MapViewOfFile(g_mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(VehGuardSharedState)));
    if (!g_shared || g_shared->magic != VG_MAGIC || g_shared->version != VG_VERSION) {
        if (g_shared) UnmapViewOfFile(g_shared);
        CloseHandle(g_mapping);
        g_shared = nullptr;
        g_mapping = nullptr;
        return SelfUnloadOrReturn();
    }

    if (IsDebuggerPresent()) {
        InterlockedOr(&g_shared->statusFlags, VG_STATUS_DEBUGGER_CONFLICT);
        LONG64 claimedHost = InterlockedExchange64(&g_shared->hostProcessHandle, 0);
        if (claimedHost != 0) {
            CloseHandle(reinterpret_cast<HANDLE>(static_cast<uintptr_t>(claimedHost)));
        }
        UnmapViewOfFile(g_shared);
        CloseHandle(g_mapping);
        g_shared = nullptr;
        g_mapping = nullptr;
        return SelfUnloadOrReturn();
    }

    wchar_t evtName[64]{};
    swprintf_s(evtName, L"Local\\CheatL_VehGuard_Evt_%lu", GetCurrentProcessId());
    g_reapplyEvent = CreateEventW(nullptr, FALSE, TRUE, evtName);
    if (!g_reapplyEvent) g_reapplyEvent = CreateEventW(nullptr, FALSE, TRUE, nullptr);
    g_writeReqEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g_writeDoneEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g_writerThread = CreateThread(nullptr, 0, WriterProc, nullptr, 0, &g_writerTid);
    g_vehHandle = AddVectoredExceptionHandler(1, VehHandler);
    if (g_vehHandle) InterlockedOr(&g_shared->statusFlags, VG_STATUS_VEH_INSTALLED);

    LONG lastEpoch = -1;
    LONG lastTidHead = 0;
    ULONGLONG lastSweepTick = 0;

    LONG iter = 0;
    while (InterlockedCompareExchange(&g_stopFlag, 0, 0) == 0) {
        ++iter;
        LONG packedBase = ((iter & 0xFF) << 8) | (g_shared->diagWantMask & 0xFF);
        if (g_shared) InterlockedExchange(&g_shared->diagWantMask, (1 << 16) | packedBase);
        WaitForSingleObject(g_reapplyEvent, 20);
        if (g_shared) InterlockedExchange(&g_shared->diagWantMask, (2 << 16) | packedBase);
        if (InterlockedCompareExchange(&g_stopFlag, 0, 0) != 0) break;

        bool deadHost = false;
        LONG64 hostRaw = InterlockedCompareExchange64(&g_shared->hostProcessHandle, 0, 0);
        if (hostRaw != 0) {
            HANDLE hostH = reinterpret_cast<HANDLE>(static_cast<uintptr_t>(hostRaw));
            if (WaitForSingleObject(hostH, 0) == WAIT_OBJECT_0) {
                InterlockedOr(&g_shared->statusFlags, VG_STATUS_HOST_DEAD);
                deadHost = true;
            }
        }
        bool debuggerAttached = IsDebuggerPresent() != FALSE;
        bool leaseExpired = GetTickCount64() > g_shared->leaseDeadlineTick64;
        if (debuggerAttached) InterlockedOr(&g_shared->statusFlags, VG_STATUS_DEBUGGER_CONFLICT);
        if (leaseExpired) InterlockedOr(&g_shared->statusFlags, VG_STATUS_LEASE_EXPIRED);
        bool stopRequested = (InterlockedCompareExchange(&g_shared->statusFlags, 0, 0) & VG_STATUS_STOP_REQUESTED) != 0;

        if (deadHost || leaseExpired || stopRequested || debuggerAttached) {
            uint64_t zeroAddr[VG_MAX_SLOTS]{};
            uint8_t zeroSize[VG_MAX_SLOTS]{};
            bool unused = false;
            bool unusedFail = false;
            ApplyAllThreads(zeroAddr, zeroSize, 0, unused, unusedFail);
            InterlockedExchange(&g_shared->armedMask, 0);
            break;
        }

        LONG epoch = InterlockedCompareExchange(&g_shared->configEpoch, 0, 0);
        LONG armedNow = InterlockedCompareExchange(&g_shared->armedMask, 0, 0);
        LONG ownedNow = static_cast<LONG>(g_appliedOwnedMask);
        LONG tidHead = InterlockedCompareExchange(&g_tidHead, 0, 0);
        ULONGLONG now = GetTickCount64();

        if (epoch != lastEpoch || armedNow != ownedNow || tidHead != lastTidHead || (now - lastSweepTick) >= 200) {
            uint64_t wantAddr[VG_MAX_SLOTS]{};
            uint8_t wantSize[VG_MAX_SLOTS]{};
            uint32_t wantMask = 0;
            LONG armed = InterlockedCompareExchange(&g_shared->armedMask, 0, 0);
            for (int s = 0; s < VG_MAX_SLOTS; ++s) {
                uint8_t flags = static_cast<uint8_t>(g_shared->slots[s].watchSize & VG_WATCH_ACCESS_RW);
                uint8_t rawWs = static_cast<uint8_t>(g_shared->slots[s].watchSize & 0x3Fu);
                uint8_t ws = rawWs ? rawWs : g_shared->slots[s].size;
                if ((armed & (1L << s)) != 0 && ValidAlignedWatch(g_shared->slots[s].address, g_shared->slots[s].size, ws)) {
                    wantMask |= (1u << s);
                    wantAddr[s] = g_shared->slots[s].address;
                    wantSize[s] = static_cast<uint8_t>(ws | flags);
                }
            }
            bool conflict = false;
            bool applyFailed = false;
            LONG appliedCount = 0;
            ApplyAllThreads(wantAddr, wantSize, wantMask, conflict, applyFailed, &appliedCount);
            if (applyFailed && wantMask != 0 && appliedCount == 0) {
                InterlockedOr(&g_shared->statusFlags, VG_STATUS_DR_APPLY_FAILED);
            }
            if (conflict) {
                InterlockedOr(&g_shared->statusFlags, VG_STATUS_DEBUGGER_CONFLICT);
                uint64_t zeroAddr[VG_MAX_SLOTS]{};
                uint8_t zeroSize[VG_MAX_SLOTS]{};
                bool unused = false;
                bool unusedFail = false;
                ApplyAllThreads(zeroAddr, zeroSize, 0, unused, unusedFail);
                break;
            }
            InterlockedExchange(&g_shared->appliedEpoch, epoch);
            lastEpoch = epoch;
            lastTidHead = tidHead;
            lastSweepTick = now;
        }
    }

    // Final disarm sweep before tearing down VEH handler so no thread retains armed DR0-DR3.
    bool disarmIncomplete = false;
    if (g_appliedOwnedMask != 0 || InterlockedCompareExchange(&g_vehOwnedMask, 0, 0) != 0) {
        uint64_t zeroAddr[VG_MAX_SLOTS]{};
        uint8_t zeroSize[VG_MAX_SLOTS]{};
        bool unused = false;
        bool unusedFail = false;
        ApplyAllThreads(zeroAddr, zeroSize, 0, unused, unusedFail, nullptr, &disarmIncomplete);
    }
    if (g_shared) InterlockedExchange(&g_shared->armedMask, 0);
    InterlockedExchange(&g_stopFlag, 1);
    if (g_shared) InterlockedOr(&g_shared->statusFlags, VG_STATUS_STOPPED);
    if (g_writeReqEvent) SetEvent(g_writeReqEvent);
    bool writerExited = true;
    if (g_writerThread) {
        writerExited = (WaitForSingleObject(g_writerThread, 500) == WAIT_OBJECT_0);
        if (writerExited) {
            CloseHandle(g_writerThread);
            g_writerThread = nullptr;
        }
    }
    // Only remove VEH and unload DLL when all owned DRx bits were cleanly cleared.
    // Remove VEH FIRST, then wait for in-flight VehHandler invocations to drain + grace period.
    if (g_vehHandle && !disarmIncomplete) {
        RemoveVectoredExceptionHandler(g_vehHandle);
        g_vehHandle = nullptr;
        for (int i = 0; i < 500 && InterlockedCompareExchange(&g_inFlightVeh, 0, 0) > 0; ++i) Sleep(1);
        Sleep(10);
    }
    if (g_shared) {
        LONG64 claimedHost = InterlockedExchange64(&g_shared->hostProcessHandle, 0);
        if (claimedHost != 0) {
            CloseHandle(reinterpret_cast<HANDLE>(static_cast<uintptr_t>(claimedHost)));
        }
    }
    const bool safeToUnload = !disarmIncomplete && writerExited
        && g_vehHandle == nullptr
        && InterlockedCompareExchange(&g_inFlightVeh, 0, 0) == 0;
    if (!safeToUnload) {
        // Safe leak: mark unsafe-leak BEFORE returning so re-attaching hosts never force FreeLibrary under live code/data.
        if (g_shared) InterlockedOr(&g_shared->statusFlags, VG_STATUS_UNSAFE_LEAK);
        return 0;
    }
    if (g_shared) {
        UnmapViewOfFile(g_shared);
        g_shared = nullptr;
    }
    if (g_mapping) { CloseHandle(g_mapping); g_mapping = nullptr; }
    // Keep g_reapplyEvent valid until DLL_PROCESS_DETACH so concurrent DLL_THREAD_ATTACH cannot race CloseHandle.
    if (g_writeReqEvent) { CloseHandle(g_writeReqEvent); g_writeReqEvent = nullptr; }
    if (g_writeDoneEvent) { CloseHandle(g_writeDoneEvent); g_writeDoneEvent = nullptr; }
    return SelfUnloadOrReturn();
}

} // namespace

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID lpvReserved) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_selfModule = hModule;
        InitializeCriticalSection(&g_vehLock);
        g_vehLockInit = true;
        g_workerThread = CreateThread(nullptr, 0, WorkerProc, nullptr, 0, &g_workerTid);
    } else if (reason == DLL_THREAD_ATTACH) {
        if (InterlockedCompareExchange(&g_stopFlag, 0, 0) == 0) {
            LONG idx = InterlockedIncrement(&g_tidHead) - 1;
            g_tidRing[static_cast<uint32_t>(idx) % TID_RING_SIZE] = GetCurrentThreadId();
            HANDLE hReapply = g_reapplyEvent;
            if (hReapply) SetEvent(hReapply);
        }
    } else if (reason == DLL_PROCESS_DETACH) {
        InterlockedExchange(&g_processDetaching, 1);
        InterlockedExchange(&g_stopFlag, 1);
        if (g_reapplyEvent) SetEvent(g_reapplyEvent);
        if (g_writeReqEvent) SetEvent(g_writeReqEvent);
        if (lpvReserved == nullptr && g_vehHandle) {
            RemoveVectoredExceptionHandler(g_vehHandle);
            g_vehHandle = nullptr;
        }
        if (lpvReserved == nullptr && g_reapplyEvent) {
            CloseHandle(g_reapplyEvent);
            g_reapplyEvent = nullptr;
        }
        if (g_workerThread && GetCurrentThreadId() != g_workerTid) {
            CloseHandle(g_workerThread);
            g_workerThread = nullptr;
        }
        if (g_vehLockInit && lpvReserved == nullptr && InterlockedCompareExchange(&g_inFlightVeh, 0, 0) == 0) {
            DeleteCriticalSection(&g_vehLock);
            g_vehLockInit = false;
        }
    }
    return TRUE;
}
