#include <iostream>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <sstream>
#include <vector>

#include <Windows.h>
#include <cassert>
#include <TlHelp32.h>

#include <coreclr_delegates.h>
#include <hostfxr.h>
#include <nethost.h>

#include "runtime.h"

using namespace std;
using namespace std::filesystem;

namespace runtime {
    // Func aliases for hostfxr
    using HostInitFn = hostfxr_initialize_for_dotnet_command_line_fn;
    using HostGetDelegateFn = hostfxr_get_runtime_delegate_fn;
    using HostCloseFn = hostfxr_close_fn;
    using HostLoadAssemblyFn = load_assembly_and_get_function_pointer_fn;
    // Entry point func type alias
    typedef void(CORECLR_DELEGATE_CALLTYPE* ComponentEntryFn)();
    typedef int(__cdecl* ProcessInternalCallbackFn)(void*, void*, void*, void*);
    typedef void(__thiscall* ProcessInternalFn)(void*, void*, void*);
    // Origins' collision-pair predicate is a __thiscall with two stack
    // arguments.  Model it as __fastcall so the detour preserves ECX/EDX
    // while exposing those two stack arguments without an assembly shim.
    typedef int(__fastcall* CollisionPairFilterFn)(void*, void*, void*, void*);
    typedef void(__thiscall* ProcessPrimitiveCullingFn)(void*, void*, int, uint8_t, int);
    typedef void(__cdecl* RockGaussianBlurFn)(
        void*, uint32_t, uint32_t, uint32_t, uint32_t, uint32_t,
        uint32_t, uint32_t, uint32_t, uint32_t, uint32_t, uint32_t,
        uint32_t, uint32_t, uint32_t, uint32_t, uint32_t, uint32_t
    );
    typedef void(__cdecl* RockDofBlurFn)(
        uint32_t, uint32_t, uint32_t, uint32_t, uint32_t, uint32_t, uint32_t,
        uint32_t, uint32_t, uint32_t, uint32_t, uint32_t, uint32_t, uint32_t
    );
    typedef void(__cdecl* DrawScreenTriangleFn)(
        float, float, float, float, float, float, float, float,
        int, int, int, int, uint32_t
    );
    typedef void(__thiscall* DrawPrimitiveUpFn)(
        void*, uint32_t, uint32_t, const void*, uint32_t
    );

    // Funcs from hostfxr
    static HostInitFn hostInitFn = nullptr;
    static HostGetDelegateFn hostGetDelegateFn = nullptr;
    static HostCloseFn hostCloseFn = nullptr;
    static HostLoadAssemblyFn hostLoadAssemblyFn = nullptr;
    static ProcessInternalCallbackFn managedProcessInternal = nullptr;
    static ProcessInternalFn processInternalBase = nullptr;
    static CollisionPairFilterFn collisionPairFilterBase = nullptr;
    typedef void(__fastcall* SnowControllerTickFn)(void* self, void* edx, float deltaTime);
    static SnowControllerTickFn snowControllerTickBase = nullptr;
    static void* forceFeedbackInputTestBase = nullptr;
    static void* forceFeedbackInputTestSkip = nullptr;
    static ProcessPrimitiveCullingFn processPrimitiveCullingBase = nullptr;
    static RockGaussianBlurFn rockGaussianBlurBase = nullptr;
    static RockDofBlurFn rockDofBlurBase = nullptr;
    static DrawScreenTriangleFn drawScreenTriangleBase = nullptr;

    static string pointer_text(uintptr_t value) {
        ostringstream stream;
        stream << "0x" << uppercase << hex << setw(8) << setfill('0') << value;
        return stream.str();
    }

    static void log_message(const string& message) {
        char executablePath[MAX_PATH]{};
        GetModuleFileNameA(nullptr, executablePath, MAX_PATH);
        ofstream log(path(executablePath).parent_path() / "BmSDK.Host.log", ios::app | ios::binary);
        if (log.is_open()) log << message << "\r\n";
        OutputDebugStringA(("BmSDK.Host: " + message + "\n").c_str());
    }

    static void __cdecl log_missing_force_feedback_input() noexcept {
        static LONG logged = 0;
        if (InterlockedCompareExchange(&logged, 1, 0) == 0) {
            try {
                log_message("Skipped controller vibration while the player's input was detached.");
            } catch (...) {
                // The unavailable input has already been handled.
            }
        }
    }

    static __declspec(naked) void force_feedback_input_guard() {
        __asm {
            // ECX is the PlayerInput loaded by the original function.
            test ecx, ecx
            jz no_input
            jmp dword ptr [forceFeedbackInputTestBase]
        no_input:
            call log_missing_force_feedback_input
            jmp dword ptr [forceFeedbackInputTestSkip]
        }
    }

    static void __fastcall process_internal_detour(void* self, void*, void* stack, void* result) {
        // The actual Origins UnrealScript dispatcher takes (this, FFrame,
        // result). FFrame stores the active UFunction at +0x08. The old
        // nearby four-argument hook saw actor ticks but not this interpreter,
        // so character-selection redirects could never be reached.
        auto* function = stack == nullptr
            ? nullptr
            : *reinterpret_cast<void**>(static_cast<uint8_t*>(stack) + 0x08);

        // A zero result means a managed redirect handled the function and
        // intentionally suppresses UE3's original implementation.
        const int should_call_base = managedProcessInternal == nullptr
            ? 1
            : managedProcessInternal(self, stack, result, function);

        if (should_call_base != 0 && processInternalBase != nullptr) {
            processInternalBase(self, stack, result);
        }
    }

    static void __fastcall snow_controller_tick_detour(void* self, void* edx, float deltaTime) {
        // MDeformableSnowController tick (VA 0x00B9DD50). The vanilla tick
        // drops deformers whose object or +0x238 actor is gone, but only when
        // the frame counter at 0x01800118 has (counter & 0x1F) != 0. On every
        // 32nd frame it jumps straight to FUN_00B9AE80, which reads
        // Entry+0x228 with no check. Destroying a pawn (parking P3/P4 in 4P)
        // can leave a GC-cleared slot. The Nov 30 fatal at 0x00B9AF39 had
        // EDI=0, index 1. Compact the list the same way the vanilla purge
        // does (order kept) before every tick.
        if (self != nullptr) {
            auto* controller = static_cast<uint8_t*>(self);
            auto* data = *reinterpret_cast<uint8_t**>(controller + 0x1C8);
            auto& count = *reinterpret_cast<int32_t*>(controller + 0x1CC);
            if (data != nullptr && count > 0) {
                int32_t kept = 0;
                for (int32_t index = 0; index < count; ++index) {
                    auto* slot = data + index * 8;
                    auto* deformer = *reinterpret_cast<uint8_t**>(slot);
                    if (deformer == nullptr
                        || *reinterpret_cast<void**>(deformer + 0x238) == nullptr) {
                        continue;
                    }
                    if (kept != index) {
                        memmove(data + kept * 8, slot, 8);
                    }
                    ++kept;
                }
                if (kept != count) {
                    static LONG purgedSlots = 0;
                    const LONG removed = count - kept;
                    count = kept;
                    if (InterlockedExchangeAdd(&purgedSlots, removed) == 0) {
                        log_message(
                            "Removed a destroyed snow deformer before the snow "
                            "controller tick (Nov 30 fatal 0x00B9AF39 guard)."
                        );
                    }
                }
            }
        }

        if (snowControllerTickBase != nullptr) {
            snowControllerTickBase(self, edx, deltaTime);
        }
    }

    static int __fastcall collision_pair_filter_detour(
        void* self,
        void* edx,
        void* other,
        void* optionalActor
    ) {
        // FUN_006264F0 unconditionally reads Other+0xA0. During Croc's
        // synchronized pin, the secondary local pawn can be detached before
        // the forced movement sweep has discarded its empty collision hit.
        // The vanilla predicate then faults at VA 0x00626512. An empty pair
        // cannot collide, so reject it before entering the original function.
        if (other == nullptr) {
            static LONG rejectedNullPairs = 0;
            if (InterlockedIncrement(&rejectedNullPairs) == 1) {
                log_message(
                    "Prevented a null collision pair during forced pawn movement "
                    "(Killer Croc pin/death crash guard)."
                );
            }
            return 0;
        }

        return collisionPairFilterBase == nullptr
            ? 0
            : collisionPairFilterBase(self, edx, other, optionalActor);
    }

    static uint8_t* get_module_base() {
        // BatmanOrigins.exe never unloads during a process lifetime. Cache
        // its image base once instead of calling GetModuleHandle from every
        // post-process draw and blur invocation.
        static auto* module = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
        return module;
    }

    static int get_local_player_count() {
        constexpr uintptr_t gEnginePointerRva = 0x014F62B4;
        auto* module = get_module_base();
        if (module == nullptr) return 0;

        const auto engine = *reinterpret_cast<uintptr_t*>(module + gEnginePointerRva);
        if (engine == 0) return 0;

        const int count = *reinterpret_cast<int*>(engine + 0x4D0);
        return count >= 1 && count <= 4 ? count : 0;
    }

    static void __cdecl rock_gaussian_blur_detour(
        void* view,
        uint32_t x,
        uint32_t y,
        uint32_t width,
        uint32_t height,
        uint32_t bloomScale,
        uint32_t oneF,
        uint32_t one,
        uint32_t uvX,
        uint32_t uvY,
        uint32_t uvWidth,
        uint32_t uvHeight,
        uint32_t p12,
        uint32_t p13,
        uint32_t p14,
        uint32_t p15,
        uint32_t p16,
        uint32_t p17
    ) {
        const bool splitScreen = get_local_player_count() >= 2 && view != nullptr;
        int32_t originalViewX = 0;
        int32_t originalViewY = 0;
        if (splitScreen) {
            auto* viewBytes = static_cast<uint8_t*>(view);
            originalViewX = *reinterpret_cast<int32_t*>(viewBytes + 0x40);
            originalViewY = *reinterpret_cast<int32_t*>(viewBytes + 0x44);

            // Unlike City, Origins' outer Gaussian wrapper ignores its x/y
            // arguments.  Its inner pass re-reads FViewInfo::X/Y at +0x40/
            // +0x44, so mutating the ignored arguments cannot redirect the
            // shared half-resolution target.  Zero only those two fields for
            // the duration of the blur, then restore the real viewport.
            *reinterpret_cast<int32_t*>(viewBytes + 0x40) = 0;
            *reinterpret_cast<int32_t*>(viewBytes + 0x44) = 0;
        }

        rockGaussianBlurBase(
            view,
            x,
            y,
            width,
            height,
            bloomScale,
            oneF,
            one,
            uvX,
            uvY,
            uvWidth,
            uvHeight,
            p12,
            p13,
            p14,
            p15,
            p16,
            p17
        );

        if (splitScreen) {
            auto* viewBytes = static_cast<uint8_t*>(view);
            *reinterpret_cast<int32_t*>(viewBytes + 0x40) = originalViewX;
            *reinterpret_cast<int32_t*>(viewBytes + 0x44) = originalViewY;
        }
    }

    static void __cdecl rock_dof_blur_detour(
        uint32_t dofEnabled,
        uint32_t motionBlurEnabled,
        uint32_t sizeX,
        uint32_t x,
        uint32_t y,
        uint32_t width,
        uint32_t height,
        uint32_t bloomScale,
        uint32_t oneF,
        uint32_t one,
        uint32_t uvX,
        uint32_t uvY,
        uint32_t uvWidth,
        uint32_t uvHeight
    ) {
        const bool splitScreen = get_local_player_count() >= 2;

        rockDofBlurBase(
            dofEnabled,
            motionBlurEnabled,
            sizeX,
            splitScreen ? 0 : x,
            splitScreen ? 0 : y,
            width,
            height,
            bloomScale,
            oneF,
            one,
            uvX,
            uvY,
            uvWidth,
            uvHeight
        );
    }

    struct ScreenQuadVertex {
        float x;
        float y;
        float z;
        float w;
        float u;
        float v;
        uint32_t padding0;
        uint32_t padding1;
    };

    static void __cdecl draw_screen_triangle_detour(
        float destinationX,
        float destinationY,
        float destinationWidth,
        float destinationHeight,
        float sourceX,
        float sourceY,
        float sourceWidth,
        float sourceHeight,
        int screenWidth,
        int screenHeight,
        int textureWidth,
        int textureHeight,
        uint32_t depthBits
    ) {
        const bool splitScreen = get_local_player_count() >= 2;
        auto* module = get_module_base();
        auto* dynamicRhi = module == nullptr
            ? nullptr
            : *reinterpret_cast<void**>(module + 0x014C1F14);

        if (!splitScreen || dynamicRhi == nullptr || screenWidth <= 0 || screenHeight <= 0
            || textureWidth <= 0 || textureHeight <= 0) {
            drawScreenTriangleBase(
                destinationX, destinationY, destinationWidth, destinationHeight,
                sourceX, sourceY, sourceWidth, sourceHeight,
                screenWidth, screenHeight, textureWidth, textureHeight, depthBits
            );
            return;
        }

        // Origins' stock helper emits one oversized triangle with vertices at
        // (x,y), (x+2w,y), and (x,y+2h). That is efficient for one full-screen
        // view, but in split-screen its deliberate overdraw reaches the other
        // local player's rectangle unless a scissor is active. Emit an exact
        // two-triangle quad instead. UV interpolation and the active RockOn
        // shader state remain unchanged, while no fragment can cross the view.
        const float pixelCenterOffset = *reinterpret_cast<float*>(module + 0x013C4614);
        float depth = 0.0f;
        memcpy(&depth, &depthBits, sizeof(depth));

        const auto makeVertex = [&](float pixelX, float pixelY, float texelX, float texelY) {
            ScreenQuadVertex vertex{};
            vertex.x = ((pixelX - pixelCenterOffset) * 2.0f) / static_cast<float>(screenWidth) - 1.0f;
            vertex.y = 1.0f - ((pixelY - pixelCenterOffset) * 2.0f) / static_cast<float>(screenHeight);
            vertex.z = depth;
            vertex.w = 1.0f;
            vertex.u = texelX / static_cast<float>(textureWidth);
            vertex.v = texelY / static_cast<float>(textureHeight);
            return vertex;
        };

        const float right = destinationX + destinationWidth;
        const float bottom = destinationY + destinationHeight;
        const float sourceRight = sourceX + sourceWidth;
        const float sourceBottom = sourceY + sourceHeight;
        const ScreenQuadVertex topLeft = makeVertex(destinationX, destinationY, sourceX, sourceY);
        const ScreenQuadVertex topRight = makeVertex(right, destinationY, sourceRight, sourceY);
        const ScreenQuadVertex bottomLeft = makeVertex(destinationX, bottom, sourceX, sourceBottom);
        const ScreenQuadVertex bottomRight = makeVertex(right, bottom, sourceRight, sourceBottom);
        const ScreenQuadVertex vertices[] = {
            topLeft, topRight, bottomLeft,
            topRight, bottomRight, bottomLeft
        };

        auto** vtable = *reinterpret_cast<void***>(dynamicRhi);
        const auto drawPrimitiveUp = reinterpret_cast<DrawPrimitiveUpFn>(vtable[0x290 / sizeof(void*)]);
        drawPrimitiveUp(dynamicRhi, 0, 2, vertices, sizeof(ScreenQuadVertex));
    }

    static void __fastcall process_primitive_culling_detour(
        void* self,
        void*,
        void* primitives,
        int primitiveCount,
        uint8_t validViews,
        int depth
    ) {
        // Origins uses the same culling design as Arkham City: its normal
        // pass reads only the first FViewInfo record. With a second local
        // player that means P2 receives post-process/UI effects but no world
        // primitives. Run the unmodified path first, then repeat it with P2
        // remapped into the active record at the top-level call only.
        processPrimitiveCullingBase(self, primitives, primitiveCount, validViews, depth);

        if (self == nullptr || depth != 0) return;

        // Mapped from BatmanOrigins.exe 1.0.0.0 (Steam):
        //   FSceneRenderer::Views.Data = +0x58
        //   FSceneRenderer::Views.Num  = +0x5c
        //   FSceneViewFamily::Views.Num = +0x08
        // The City build used +0x50/+0x54; Origins inserted two fields before
        // the view array. Origins' FViewInfo stride is 0x1870 bytes (verified
        // against the live P1/P2 scene-origin records), rather than City's
        // 0x17b0-byte layout.
        constexpr size_t viewsDataOffset = 0x58;
        constexpr size_t viewsCountOffset = 0x5C;
        constexpr size_t familyViewCountOffset = 0x08;
        constexpr size_t viewInfoStride = 0x1870;
        auto* bytes = static_cast<uint8_t*>(self);
        auto* viewDataField = reinterpret_cast<uint8_t**>(bytes + viewsDataOffset);
        auto* viewCountField = reinterpret_cast<int*>(bytes + viewsCountOffset);
        auto* familyViewCountField = reinterpret_cast<int*>(bytes + familyViewCountOffset);
        const int viewCount = *viewCountField;
        uint8_t* const originalViewData = *viewDataField;

        // The game supports at most four local slots. Reject obviously invalid
        // state rather than mutating renderer memory during level transitions.
        if (originalViewData == nullptr || viewCount <= 1 || viewCount > 4) return;

        const int originalFamilyViewCount = *familyViewCountField;
        for (int viewIndex = 1; viewIndex < viewCount; ++viewIndex) {
            *viewDataField = originalViewData + (viewInfoStride * viewIndex);
            *viewCountField = 1;
            *familyViewCountField = 1;

            processPrimitiveCullingBase(self, primitives, primitiveCount, validViews, depth);

            // Restore all three fields before moving to the next local view.
            *viewDataField = originalViewData;
            *viewCountField = viewCount;
            *familyViewCountField = originalFamilyViewCount;
        }
    }

    static bool get_relative_jump_delta(const uint8_t* source, const void* target, int32_t& delta) {
        const intptr_t distance = reinterpret_cast<const uint8_t*>(target) - (source + 5);
        if (distance < INT32_MIN || distance > INT32_MAX) return false;

        delta = static_cast<int32_t>(distance);
        return true;
    }

    static bool write_relative_jump(uint8_t* source, const void* target) {
        int32_t delta = 0;
        if (!get_relative_jump_delta(source, target, delta)) return false;
        source[0] = 0xE9;
        *reinterpret_cast<int32_t*>(source + 1) = delta;
        return true;
    }

    static vector<HANDLE> suspend_other_process_threads() {
        vector<HANDLE> threads;
        const DWORD currentThread = GetCurrentThreadId();
        const DWORD currentProcess = GetCurrentProcessId();
        HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snapshot == INVALID_HANDLE_VALUE) return threads;

        THREADENTRY32 entry{ sizeof(entry) };
        if (Thread32First(snapshot, &entry)) {
            do {
                if (entry.th32OwnerProcessID == currentProcess && entry.th32ThreadID != currentThread) {
                    HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME, FALSE, entry.th32ThreadID);
                    if (thread != nullptr && SuspendThread(thread) != static_cast<DWORD>(-1)) {
                        threads.push_back(thread);
                    } else if (thread != nullptr) {
                        CloseHandle(thread);
                    }
                }
            } while (Thread32Next(snapshot, &entry));
        }
        CloseHandle(snapshot);
        return threads;
    }

    static void resume_process_threads(vector<HANDLE>& threads) {
        for (HANDLE thread : threads) {
            ResumeThread(thread);
            CloseHandle(thread);
        }
        threads.clear();
    }

    static bool install_verified_entry_hook(
        const char* label,
        uintptr_t targetRva,
        const uint8_t* expectedEntry,
        size_t expectedEntrySize,
        size_t copiedPrologueBytes,
        const void* detour,
        void** original
    ) {
        constexpr size_t trampolineOffset = 16;
        constexpr size_t allocationSize = 4096;
        auto* target = reinterpret_cast<uint8_t*>(
            reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr)) + targetRva
        );

        if (memcmp(target, expectedEntry, expectedEntrySize) != 0) {
            log_message(string("ERROR: ") + label
                + " entry signature does not match this BatmanOrigins.exe; hook skipped.");
            return false;
        }

        auto* allocation = static_cast<uint8_t*>(VirtualAlloc(
            nullptr, allocationSize, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE
        ));
        if (allocation == nullptr) {
            log_message(string("ERROR: could not reserve a trampoline page for ") + label + ".");
            return false;
        }

        auto* relay = allocation;
        auto* trampoline = allocation + trampolineOffset;
        relay[0] = 0x68;
        *reinterpret_cast<uintptr_t*>(relay + 1) = reinterpret_cast<uintptr_t>(detour);
        relay[5] = 0xC3;

        memcpy(trampoline, target, copiedPrologueBytes);
        if (!write_relative_jump(trampoline + copiedPrologueBytes, target + copiedPrologueBytes)) {
            VirtualFree(allocation, 0, MEM_RELEASE);
            log_message(string("ERROR: ") + label + " trampoline cannot jump back to the game.");
            return false;
        }
        *original = trampoline;

        int32_t entryJumpDelta = 0;
        if (!get_relative_jump_delta(target, relay, entryJumpDelta)) {
            *original = nullptr;
            VirtualFree(allocation, 0, MEM_RELEASE);
            log_message(string("ERROR: ") + label + " cannot jump to its relay.");
            return false;
        }

        vector<HANDLE> pausedThreads = suspend_other_process_threads();
        DWORD oldProtection = 0;
        if (!VirtualProtect(target, copiedPrologueBytes, PAGE_EXECUTE_READWRITE, &oldProtection)) {
            resume_process_threads(pausedThreads);
            *original = nullptr;
            VirtualFree(allocation, 0, MEM_RELEASE);
            log_message(string("ERROR: could not make ") + label + " writable.");
            return false;
        }

        target[0] = 0xE9;
        *reinterpret_cast<int32_t*>(target + 1) = entryJumpDelta;
        if (copiedPrologueBytes > 5) {
            memset(target + 5, 0x90, copiedPrologueBytes - 5);
        }
        FlushInstructionCache(GetCurrentProcess(), target, copiedPrologueBytes);
        VirtualProtect(target, copiedPrologueBytes, oldProtection, &oldProtection);
        resume_process_threads(pausedThreads);

        log_message(string("Native Origins ") + label + " hook installed.");
        return true;
    }

    static bool install_rockon_bloom_clear_fix() {
        // Arkham City's bmSDK forces RockOn's half-resolution bloom target to
        // clear for every split-screen view.  Origins has the same renderer
        // sequence in FUN_0050faf0, but its FSceneView flag moved from +0x6a0
        // bit 0x100 to +0x6b0 bit 0x200 and its short branch is three bytes
        // longer.  Patch only this verified Origins instruction sequence:
        //   mov edi,[ebp+8]
        //   test dword ptr [edi+6b0],200
        //   jz +23              <- force the clear by replacing with NOPs
        constexpr uintptr_t signatureRva = 0x0010FCC6;
        constexpr size_t branchOffset = 13;
        constexpr uint8_t expected[] = {
            0x8B, 0x7D, 0x08,
            0xF7, 0x87, 0xB0, 0x06, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00,
            0x74, 0x23,
            0x8B, 0x0D, 0x14, 0x1F, 0x8C, 0x01
        };

        auto* signature = reinterpret_cast<uint8_t*>(
            reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr)) + signatureRva
        );
        if (memcmp(signature, expected, sizeof(expected)) != 0) {
            log_message(
                "ERROR: RockOn bloom-clear signature does not match this "
                "BatmanOrigins.exe; patch skipped."
            );
            return false;
        }

        auto* branch = signature + branchOffset;
        vector<HANDLE> pausedThreads = suspend_other_process_threads();
        DWORD oldProtection = 0;
        if (!VirtualProtect(branch, 2, PAGE_EXECUTE_READWRITE, &oldProtection)) {
            resume_process_threads(pausedThreads);
            log_message("ERROR: could not make the RockOn bloom-clear branch writable.");
            return false;
        }

        branch[0] = 0x90;
        branch[1] = 0x90;
        FlushInstructionCache(GetCurrentProcess(), branch, 2);
        VirtualProtect(branch, 2, oldProtection, &oldProtection);
        resume_process_threads(pausedThreads);

        log_message(
            "Native Origins RockOn bloom-clear patch installed at RVA 0x0010FCD3."
        );
        return true;
    }

    static bool install_snow_controller_null_guard() {
        // Verified MDeformableSnowController tick prologue at VA 0x00B9DD50:
        //   SUB ESP,0x10; XOR EAX,EAX; MOV [ESP],EAX; MOV [ESP+4],EAX;
        //   MOV EAX,[0x01800118]; AND EAX,0x1F; PUSH ESI; MOV ESI,ECX
        // The first five bytes (two instructions) are position-independent.
        // Thiscall with one float argument, RET 4.
        constexpr uintptr_t snowControllerTickRva = 0x0079DD50;
        constexpr uint8_t entry[] = {
            0x83, 0xEC, 0x10,
            0x33, 0xC0,
            0x89, 0x04, 0x24,
            0x89, 0x44, 0x24, 0x04,
            0xA1, 0x18, 0x01, 0x80, 0x01,
            0x83, 0xE0, 0x1F,
            0x56,
            0x8B, 0xF1
        };

        if (!install_verified_entry_hook(
                "snow-controller null guard",
                snowControllerTickRva,
                entry,
                sizeof(entry),
                5,
                reinterpret_cast<const void*>(snow_controller_tick_detour),
                reinterpret_cast<void**>(&snowControllerTickBase)
            )) {
            return false;
        }

        log_message("Native Origins deformable-snow destroyed-pawn guard active.");
        return true;
    }

    static bool install_collision_pair_null_guard() {
        // Fatal tester stack:
        //   0x00626512 FUN_006264F0+0x22  test [edi+0xA0],0x100
        //   0x00724627 FUN_00723700+0xF27 (movement/collision sweep)
        //   0x007D0395 FUN_007CF7B0+0xBE5 (pawn physics)
        // EDI is the first stack argument. The function validates its second
        // optional actor but assumes this collision participant is non-null.
        // Preserve complete instructions through MOV ESI,ECX and fail closed
        // if this exact executable signature is not present.
        constexpr uintptr_t collisionPairFilterRva = 0x002264F0;
        constexpr uint8_t entry[] = {
            0x8B, 0x44, 0x24, 0x08,
            0x56,
            0x8B, 0xF1,
            0x85, 0xC0,
            0x74, 0x12,
            0xF7, 0x80, 0x94, 0x01, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x10
        };

        if (!install_verified_entry_hook(
                "collision-pair null guard",
                collisionPairFilterRva,
                entry,
                sizeof(entry),
                7,
                reinterpret_cast<const void*>(collision_pair_filter_detour),
                reinterpret_cast<void**>(&collisionPairFilterBase)
            )) {
            return false;
        }

        log_message(
            "Native Origins Killer Croc pin/death collision guard active."
        );
        return true;
    }

    static bool install_force_feedback_input_guard() {
        // Nov 28 Croc retry dump: 0x006CF409 tried to read 0xCC with
        // ECX=0. The preceding load reads PlayerController.PlayerInput
        // (+0x458). Use the game's existing no-gamepad exit when input
        // has already been detached. Live input uses the original test.
        constexpr uintptr_t inputTestRva = 0x002CF409;
        constexpr uintptr_t noGamepadRva = 0x002CF458;
        constexpr uint8_t inputTest[] = {
            0xF6, 0x81, 0xCC, 0x00, 0x00, 0x00, 0x01, // test byte ptr [ecx+0xCC],1
            0x74, 0x46                                // jz no-gamepad exit
        };
        constexpr uint8_t noGamepadExit[] = {0x5E, 0xC2, 0x08, 0x00};
        auto* skip = get_module_base() + noGamepadRva;
        if (memcmp(skip, noGamepadExit, sizeof(noGamepadExit)) != 0) {
            log_message("ERROR: Origins force-feedback exit signature did not match; hook skipped.");
            return false;
        }

        forceFeedbackInputTestSkip = skip;
        return install_verified_entry_hook(
            "force-feedback input guard",
            inputTestRva,
            inputTest,
            sizeof(inputTest),
            7,
            reinterpret_cast<const void*>(force_feedback_input_guard),
            &forceFeedbackInputTestBase
        );
    }

    static bool install_rockon_gaussian_split_screen_fix() {
        // City routes Gaussian x/y arguments to (0,0). Origins' corresponding
        // wrapper at VA 0x009E36B0 ignores those two arguments, so the detour
        // temporarily redirects the verified FViewInfo X/Y fields instead.
        // The DOF wrapper remains untouched because its Origins layout is not
        // yet verified well enough to mutate safely.
        constexpr uintptr_t gaussianRva = 0x005E36B0;
        constexpr uint8_t gaussianEntry[] = {
            0x53, 0x8B, 0x5C, 0x24, 0x18, 0x55, 0x8B, 0x6C,
            0x24, 0x18, 0x56, 0x57, 0x8B, 0x7C, 0x24, 0x30,
            0x33, 0xF6, 0x8B, 0x4C, 0x24, 0x4C, 0xD9, 0x44
        };

        if (!install_verified_entry_hook(
                "RockGaussianBlur split-screen router",
                gaussianRva,
                gaussianEntry,
                sizeof(gaussianEntry),
                5,
                reinterpret_cast<const void*>(rock_gaussian_blur_detour),
                reinterpret_cast<void**>(&rockGaussianBlurBase)
            )) {
            return false;
        }

        log_message(
            "Native Origins RockOn Gaussian split-screen fix active; motion blur remains enabled."
        );
        return true;
    }

    static bool install_rockon_dof_motion_blur_split_screen_fix() {
        // RockOn dispatches its combined DOF/motion-blur pass through the
        // verified Origins wrapper at VA 0x009E45C0. The caller supplies the
        // active local view's x/y rectangle, but the inner pass treats those
        // coordinates as an offset into the shared scene target. In split
        // screen that makes fast motion sample the other view (the lingering
        // displaced "afterimage" seen during rapid Deathstroke rotation).
        // Route only the pass origin to the local target's (0,0); preserve the
        // view size, UV rectangle, effect enable flags, and RockOn itself.
        constexpr uintptr_t dofMotionBlurRva = 0x005E45C0;
        constexpr uint8_t entry[] = {
            0x53,
            0x56,
            0x57,
            0x8B, 0x7C, 0x24, 0x10,
            0x33, 0xDB,
            0x85, 0xFF,
            0x0F, 0x95, 0xC3
        };

        if (!install_verified_entry_hook(
                "RockDOF/motion-blur split-screen router",
                dofMotionBlurRva,
                entry,
                sizeof(entry),
                14,
                reinterpret_cast<const void*>(rock_dof_blur_detour),
                reinterpret_cast<void**>(&rockDofBlurBase)
            )) {
            return false;
        }

        log_message(
            "Native Origins RockOn DOF/motion-blur split-screen routing active; "
            "motion blur remains enabled."
        );
        return true;
    }

    static bool install_screen_triangle_split_screen_fix() {
        // Verified Origins DrawScreenTriangle helper at VA 0x009DB660. Copy
        // complete position-independent prologue instructions through the
        // stack-alignment operation, then branch back at SUB ESP,0xB0.
        constexpr uintptr_t drawScreenTriangleRva = 0x005DB660;
        constexpr uint8_t entry[] = {
            0x55, 0x8B, 0xEC, 0x83, 0xE4, 0xF0,
            0x81, 0xEC, 0xB0, 0x00, 0x00, 0x00,
            0xA1, 0x30, 0xD1, 0x7E, 0x01
        };

        if (!install_verified_entry_hook(
                "screen post-process triangle router",
                drawScreenTriangleRva,
                entry,
                sizeof(entry),
                6,
                reinterpret_cast<const void*>(draw_screen_triangle_detour),
                reinterpret_cast<void**>(&drawScreenTriangleBase)
            )) {
            return false;
        }

        log_message(
            "Native Origins split-screen post-process quads active; RockOn remains enabled."
        );
        return true;
    }

    bool install_process_internal_hook(void* callback) {
        // Detours cannot reserve a trampoline in this executable's x86 layout
        // (ERROR_NOT_ENOUGH_MEMORY). The actual Origins UnrealScript
        // dispatcher is the UFunction entrypoint at 0x00442730. Its verified
        // 14-byte prologue comprises whole instructions:
        // 83 EC 54 A1 30 D1 7E 01 33 C4 89 44 24 50.
        constexpr size_t copiedPrologueBytes = 14;
        constexpr size_t trampolineOffset = 16;
        constexpr size_t allocationSize = 4096;
        auto* target = reinterpret_cast<uint8_t*>(
            reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr)) + 0x42730
        );

        uint8_t* allocation = nullptr;
        for (uintptr_t address = 0x01000000; address < 0x7FFF0000; address += 0x10000) {
            allocation = static_cast<uint8_t*>(VirtualAlloc(
                reinterpret_cast<void*>(address), allocationSize,
                MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE));
            if (allocation != nullptr) break;
        }
        if (allocation == nullptr) {
            log_message("ERROR: could not reserve a local x86 trampoline page.");
            return false;
        }

        auto* relay = allocation;
        auto* trampoline = allocation + trampolineOffset;
        managedProcessInternal = reinterpret_cast<ProcessInternalCallbackFn>(callback);

        // relay: push absolute detour address; ret. The game entry point only
        // needs a 5-byte relative jump to this nearby relay.
        relay[0] = 0x68;
        *reinterpret_cast<uintptr_t*>(relay + 1) = reinterpret_cast<uintptr_t>(process_internal_detour);
        relay[5] = 0xC3;

        memcpy(trampoline, target, copiedPrologueBytes);
        if (!write_relative_jump(trampoline + copiedPrologueBytes, target + copiedPrologueBytes)) {
            VirtualFree(allocation, 0, MEM_RELEASE);
            log_message("ERROR: local trampoline cannot jump back to the Origins script dispatcher.");
            return false;
        }
        processInternalBase = reinterpret_cast<ProcessInternalFn>(trampoline);

        int32_t entryJumpDelta = 0;
        if (!get_relative_jump_delta(target, relay, entryJumpDelta)) {
            VirtualFree(allocation, 0, MEM_RELEASE);
            log_message("ERROR: Origins script dispatcher cannot jump to the local relay.");
            return false;
        }

        vector<HANDLE> pausedThreads = suspend_other_process_threads();
        DWORD oldProtection = 0;
        if (!VirtualProtect(target, copiedPrologueBytes, PAGE_EXECUTE_READWRITE, &oldProtection)) {
            resume_process_threads(pausedThreads);
            VirtualFree(allocation, 0, MEM_RELEASE);
            log_message("ERROR: could not make the Origins script dispatcher writable.");
            return false;
        }

        // The relay and original trampoline are fully initialized before this
        // brief, all-thread-suspended patch window.
        target[0] = 0xE9;
        *reinterpret_cast<int32_t*>(target + 1) = entryJumpDelta;
        memset(target + 5, 0x90, copiedPrologueBytes - 5);
        FlushInstructionCache(GetCurrentProcess(), target, copiedPrologueBytes);
        VirtualProtect(target, copiedPrologueBytes, oldProtection, &oldProtection);
        resume_process_threads(pausedThreads);

        log_message("Native Origins UnrealScript dispatcher hook installed.");
        return true;
    }

    static bool install_primitive_culling_fix() {
        // Verified Origins ProcessPrimitiveCulling prologue:
        //   PUSH -1; PUSH <EH handler>; MOV EAX,FS:[0]; PUSH EAX
        // All fourteen copied bytes are position-independent and end on an
        // instruction boundary immediately before SUB ESP,0x74.
        constexpr size_t copiedPrologueBytes = 14;
        constexpr size_t trampolineOffset = 16;
        constexpr size_t allocationSize = 4096;
        constexpr uintptr_t processPrimitiveCullingRva = 0x005E8880;
        auto* target = reinterpret_cast<uint8_t*>(
            reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr)) + processPrimitiveCullingRva
        );

        auto* allocation = static_cast<uint8_t*>(VirtualAlloc(
            nullptr, allocationSize, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE
        ));
        if (allocation == nullptr) {
            log_message("ERROR: could not reserve a primitive-culling trampoline page.");
            return false;
        }

        auto* relay = allocation;
        auto* trampoline = allocation + trampolineOffset;
        relay[0] = 0x68;
        *reinterpret_cast<uintptr_t*>(relay + 1) = reinterpret_cast<uintptr_t>(process_primitive_culling_detour);
        relay[5] = 0xC3;

        memcpy(trampoline, target, copiedPrologueBytes);
        if (!write_relative_jump(trampoline + copiedPrologueBytes, target + copiedPrologueBytes)) {
            VirtualFree(allocation, 0, MEM_RELEASE);
            log_message("ERROR: primitive-culling trampoline cannot jump back to the game.");
            return false;
        }
        processPrimitiveCullingBase = reinterpret_cast<ProcessPrimitiveCullingFn>(trampoline);

        int32_t entryJumpDelta = 0;
        if (!get_relative_jump_delta(target, relay, entryJumpDelta)) {
            VirtualFree(allocation, 0, MEM_RELEASE);
            processPrimitiveCullingBase = nullptr;
            log_message("ERROR: primitive-culling function cannot jump to its relay.");
            return false;
        }

        vector<HANDLE> pausedThreads = suspend_other_process_threads();
        DWORD oldProtection = 0;
        if (!VirtualProtect(target, copiedPrologueBytes, PAGE_EXECUTE_READWRITE, &oldProtection)) {
            resume_process_threads(pausedThreads);
            VirtualFree(allocation, 0, MEM_RELEASE);
            processPrimitiveCullingBase = nullptr;
            log_message("ERROR: could not make primitive-culling code writable.");
            return false;
        }

        target[0] = 0xE9;
        *reinterpret_cast<int32_t*>(target + 1) = entryJumpDelta;
        memset(target + 5, 0x90, copiedPrologueBytes - 5);
        FlushInstructionCache(GetCurrentProcess(), target, copiedPrologueBytes);
        VirtualProtect(target, copiedPrologueBytes, oldProtection, &oldProtection);
        resume_process_threads(pausedThreads);

        log_message("Native Origins primitive-culling split-screen fix installed.");
        return true;
    }

    // Filesystem helpers
    static path get_plugin_path() {
        wstring result(MAX_PATH, L'\0');
        GetModuleFileName(NULL, result.data(), MAX_PATH);
        return path(result);
    }

    static path get_game_dir() { return get_plugin_path().parent_path(); }

    static void* load_library(const char_t* path) {
        HMODULE h = LoadLibraryW(path);
        return (void*)h;
    }

    static void* get_export(void* h, const char* name) {
        if (h == nullptr) return nullptr;
        void* f = GetProcAddress((HMODULE)h, name);
        return f;
    }

    // Using the nethost library, discover the location of hostfxr and get exports
    static bool load_hostfxr() {
        // Point to local hostfxr.dll (or fall back to global .NET copy if not a publish build)
        const wstring assemblyPath = get_game_dir().wstring() + L"\\sdk\\BmSDK.dll";
        get_hostfxr_parameters params{ sizeof(get_hostfxr_parameters), assemblyPath.c_str(), nullptr };

        // Pre-allocate a large buffer for the path to hostfxr
        char_t buffer[MAX_PATH];
        size_t buffer_size = sizeof(buffer) / sizeof(char_t);
        int rc = get_hostfxr_path(buffer, &buffer_size, &params);
        if (rc != 0)
            return false;

        // Load hostfxr and get desired exports
        void* lib = load_library(buffer);
        if (lib == nullptr) return false;
        hostInitFn = (HostInitFn)get_export(lib, "hostfxr_initialize_for_dotnet_command_line");
        hostGetDelegateFn = (HostGetDelegateFn)get_export(lib, "hostfxr_get_runtime_delegate");
        hostCloseFn = (HostCloseFn)get_export(lib, "hostfxr_close");

        return (hostInitFn && hostGetDelegateFn && hostCloseFn);
    }

    // Load and initialize .NET Core and get desired function pointer for scenario
    static HostLoadAssemblyFn get_dotnet_load_assembly(const char_t* assembly_path) {
        // Load .NET Core
        void* hostLoadAssemblyFn = nullptr;
        hostfxr_handle cxt = nullptr;
        const char_t* argv[] = { assembly_path };
        int rc = hostInitFn(1, argv, nullptr, &cxt);
        if (rc != 0 || cxt == nullptr) {
            std::cerr << "Init failed: " << std::hex << std::showbase << rc << std::endl;
            hostCloseFn(cxt);
            return nullptr;
        }

        // Get the load assembly function pointer
        rc = hostGetDelegateFn(
            cxt,
            hdt_load_assembly_and_get_function_pointer,
            &hostLoadAssemblyFn);
        if (rc != 0 || hostLoadAssemblyFn == nullptr)
            std::cerr << "Get delegate failed: " << std::hex << std::showbase << rc << std::endl;

        hostCloseFn(cxt);
        return (HostLoadAssemblyFn)hostLoadAssemblyFn;
    }

    void load_dll() {
        log_message("Loading managed Origins host.");
        // Load HostFxr and get exported hosting functions
        if (!load_hostfxr()) {
            log_message("ERROR: load_hostfxr failed.");
            return;
        }

        // Initialize and start the .NET Core runtime
        const wstring basePath = get_game_dir();
        const wstring asmPath = L"\\sdk\\BmSDK";
        const wstring dotnetDllPath = basePath + L"\\sdk\\BmSDK.dll";
        hostLoadAssemblyFn = get_dotnet_load_assembly(dotnetDllPath.c_str());
        if (hostLoadAssemblyFn == nullptr) {
            log_message("ERROR: managed assembly loader initialization failed.");
            return;
        }

        // Load managed assembly and get function pointer to a managed method
        const wstring dotnetType = L"BmSDK.Framework.Loader, BmSDK";
        const wstring dotnetMethod = L"GuardedDllMain";

        // Function pointer to managed delegate
        ComponentEntryFn GuardedDllMain = nullptr;
        int rc = hostLoadAssemblyFn(
            dotnetDllPath.c_str(),
            dotnetType.c_str(),
            dotnetMethod.c_str(),
            UNMANAGEDCALLERSONLY_METHOD,
            nullptr,
            (void**)&GuardedDllMain);

        if (rc != 0 || GuardedDllMain == nullptr) {
            log_message("ERROR: could not acquire Loader.GuardedDllMain.");
            return;
        }

        ProcessInternalCallbackFn NativeProcessInternal = nullptr;
        const wstring nativeCallbackMethod = L"NativeProcessInternal";
        rc = hostLoadAssemblyFn(
            dotnetDllPath.c_str(),
            dotnetType.c_str(),
            nativeCallbackMethod.c_str(),
            UNMANAGEDCALLERSONLY_METHOD,
            nullptr,
            (void**)&NativeProcessInternal);

        if (rc != 0 || NativeProcessInternal == nullptr) {
            log_message("ERROR: could not acquire Loader.NativeProcessInternal.");
            return;
        }

        GuardedDllMain();
        if (install_process_internal_hook(reinterpret_cast<void*>(NativeProcessInternal))) {
            install_collision_pair_null_guard();
            install_snow_controller_null_guard();
            install_force_feedback_input_guard();
            install_primitive_culling_fix();
            install_rockon_bloom_clear_fix();
            install_rockon_gaussian_split_screen_fix();
            install_rockon_dof_motion_blur_split_screen_fix();
            install_screen_triangle_split_screen_fix();
            log_message(
                "Native Origins RockOn remains enabled with per-view Gaussian "
                "and DOF/motion-blur routing."
            );
            log_message("Managed Origins host returned from startup.");
        }
    }

}
