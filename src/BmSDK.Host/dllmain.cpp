#include <Windows.h>

#include "runtime.h"

static DWORD WINAPI load_runtime_after_startup(LPVOID) {
    // Origins reaches the main menu well before this delay completes. The
    // managed loader then binds its only detour from the verified UE3 path.
    Sleep(25000);
    runtime::load_dll();
    return 0;
}

static void init_runtime(HMODULE module) {
    DisableThreadLibraryCalls(module);

    // Do not attach the Arkham City FEngineLoop::PreInit hook here: its RVA
    // does not apply to Origins. Start the managed host after the engine is
    // already initialized instead.
    HANDLE worker = CreateThread(nullptr, 0, load_runtime_after_startup, nullptr, 0, nullptr);
    if (worker != nullptr) {
        CloseHandle(worker);
    }
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID lpReserved) {
    switch (ul_reason_for_call) {
        case DLL_PROCESS_ATTACH:
            init_runtime(hModule);
            break;
        case DLL_THREAD_ATTACH:
        case DLL_THREAD_DETACH:
        case DLL_PROCESS_DETACH:
            break;
    }
    return TRUE;
}
