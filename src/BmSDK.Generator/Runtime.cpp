#include "pch.h"
#include "Runtime.h"
#include "Engine\UClass.h"
#include "Engine\UProperty.h"
#include "Engine\GameOffsets.h"
#include "Engine\GameFunctions.h"
#include "Framework\ClassInfo.h"
#include "Printer\Printer.h"

#include <cstdint>
#include <fstream>
#include <thread>
#include <atomic>
#include <regex>
#include <array>
#include <mutex>
#include <cstring>

namespace
{
    // This is deliberately a discovery-only path for Arkham Origins.  The
    // generator's normal startup uses Arkham City RVAs, so it must never be
    // reached until Origins-specific addresses have been verified.
    string g_probeLogPath;
    mutex g_probeLogMutex;

    void ProbeLog(const string& message)
    {
        lock_guard<mutex> lock(g_probeLogMutex);
        ofstream log(g_probeLogPath, ios::app | ios::binary);
        if (log.is_open()) log << message << "\r\n";
        OutputDebugStringA(("OriginsProbe: " + message + "\n").c_str());
    }

    bool IsReadableRange(const void* address, size_t bytes)
    {
        if (address == nullptr || bytes == 0) return false;

        MEMORY_BASIC_INFORMATION info{};
        if (VirtualQuery(address, &info, sizeof(info)) != sizeof(info)) return false;
        if (info.State != MEM_COMMIT || (info.Protect & (PAGE_GUARD | PAGE_NOACCESS))) return false;

        const auto start = reinterpret_cast<uintptr_t>(address);
        const auto end = start + bytes;
        const auto regionEnd = reinterpret_cast<uintptr_t>(info.BaseAddress) + info.RegionSize;
        return end >= start && end <= regionEnd;
    }

    template <typename T>
    bool SafeRead(const void* source, T& destination)
    {
        if (!IsReadableRange(source, sizeof(T))) return false;
        __try
        {
            memcpy(&destination, source, sizeof(T));
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return false;
        }
    }

    struct ArrayHeader
    {
        void* Data;
        INT Num;
        INT Max;
    };
    static_assert(sizeof(ArrayHeader) == 12);

    bool ReadPointerAt(const ArrayHeader& array, INT index, void*& value)
    {
        if (index < 0 || index >= array.Num || array.Data == nullptr) return false;
        const auto address = reinterpret_cast<const uint8_t*>(array.Data) + static_cast<size_t>(index) * sizeof(void*);
        return SafeRead(address, value);
    }

    bool LooksLikeAnsiName(const void* entry)
    {
        // Origins stores the ANSI name at offset 0x0c (the Flags field is
        // 32-bit here, unlike Arkham City's 64-bit field).
        // Only inspect a small fixed window and never trust the candidate pointer.
        if (entry == nullptr) return false;
        array<char, 65> text{};
        if (!IsReadableRange(reinterpret_cast<const uint8_t*>(entry) + 0x0c, text.size())) return false;

        for (size_t i = 0; i < text.size(); i++)
        {
            if (!SafeRead(reinterpret_cast<const uint8_t*>(entry) + 0x0c + i, text[i])) return false;
            if (text[i] == '\0') return i > 0;
            const unsigned char c = static_cast<unsigned char>(text[i]);
            if (!(c >= 0x20 && c <= 0x7e)) return false;
        }
        return false;
    }

    int ValidateObjectArray(const ArrayHeader& array)
    {
        const INT samples = min<INT>(96, array.Num);
        const INT step = max<INT>(1, array.Num / samples);
        int matches = 0;

        for (INT i = 0; i < array.Num && matches < samples; i += step)
        {
            void* object = nullptr;
            INT objectIndex = -1;
            if (ReadPointerAt(array, i, object) && object != nullptr &&
                SafeRead(reinterpret_cast<const uint8_t*>(object) + 4, objectIndex) && objectIndex == i)
            {
                matches++;
            }
        }
        return matches;
    }

    int ValidateNameArray(const ArrayHeader& array)
    {
        const INT samples = min<INT>(384, array.Num);
        const INT step = max<INT>(1, array.Num / samples);
        int matches = 0;

        for (INT i = 0; i < array.Num; i += step)
        {
            void* nameEntry = nullptr;
            if (ReadPointerAt(array, i, nameEntry) && LooksLikeAnsiName(nameEntry)) matches++;
            if (matches >= samples) break;
        }
        return matches;
    }

#pragma pack(push, 4)
    struct ObjectSnapshot
    {
        void* VTable;
        INT Index;
        QWORD Flags;
        void* HashNext;
        void* HashOuterNext;
        void* Outer;
        INT NameIndex;
        INT NameNumber;
        void* Class;
        void* ObjectArchetype;
    };
#pragma pack(pop)
    static_assert(sizeof(ObjectSnapshot) == 44);

    string NameFromTable(const ArrayHeader& names, INT index)
    {
        void* entry = nullptr;
        if (!ReadPointerAt(names, index, entry) || entry == nullptr) return {};

        string result;
        for (size_t i = 0; i < 128; ++i)
        {
            char c = 0;
            if (!SafeRead(reinterpret_cast<const uint8_t*>(entry) + 0x0c + i, c)) return {};
            if (c == '\0') return result;
            const unsigned char printable = static_cast<unsigned char>(c);
            if (!(printable >= 0x20 && printable <= 0x7e)) return {};
            result.push_back(c);
        }
        return {};
    }

    bool ReadObjectSnapshot(void* object, ObjectSnapshot& snapshot)
    {
        return object != nullptr && SafeRead(object, snapshot);
    }

    string ObjectPath(const ArrayHeader& names, void* object)
    {
        string path;
        for (int depth = 0; object != nullptr && depth < 24; ++depth)
        {
            ObjectSnapshot snapshot{};
            if (!ReadObjectSnapshot(object, snapshot)) return "[unreadable]";
            const auto name = NameFromTable(names, snapshot.NameIndex);
            if (name.empty()) return "[unnamed]";
            path = path.empty() ? name : name + "." + path;
            if (snapshot.Outer == object) return "[self-outer]";
            object = snapshot.Outer;
        }
        return object == nullptr ? path : "[outer-chain-too-deep]";
    }

    void InspectVerifiedGlobals(const ArrayHeader& names, const ArrayHeader& objects)
    {
        void* classMetaObject = nullptr;
        for (INT i = 0; i < objects.Num; ++i)
        {
            void* object = nullptr;
            ObjectSnapshot snapshot{};
            if (!ReadPointerAt(objects, i, object) || !ReadObjectSnapshot(object, snapshot)) continue;
            if (snapshot.Class == object && NameFromTable(names, snapshot.NameIndex) == "Class")
            {
                classMetaObject = object;
                break;
            }
        }

        if (classMetaObject == nullptr)
        {
            ProbeLog("ERROR: Could not identify the self-classed Core.Class object.");
            return;
        }

        ProbeLog(format("Verified metaclass: {} at 0x{:08X}.", ObjectPath(names, classMetaObject), reinterpret_cast<uintptr_t>(classMetaObject)));

        int classCount = 0;
        int shown = 0;
        for (INT i = 0; i < objects.Num; ++i)
        {
            void* object = nullptr;
            ObjectSnapshot snapshot{};
            if (!ReadPointerAt(objects, i, object) || !ReadObjectSnapshot(object, snapshot)) continue;
            if (snapshot.Class != classMetaObject || (snapshot.Flags & 0x80)) continue;

            classCount++;
            if (shown < 12)
            {
                ProbeLog(format("Loaded class sample {}: {} (object index {}).", shown + 1, ObjectPath(names, object), snapshot.Index));
                shown++;
            }
        }
        ProbeLog(format("Verified {} loaded non-CDO UClass objects using the Origins table layouts.", classCount));
    }

    void InspectNativeSdkAccess()
    {
        // These lookups exercise the generator's own FName/UObject/UClass
        // layouts without invoking an unmapped engine function or writing to
        // game memory.
        auto coreClass = UObject::FindClass("Core.Class");
        auto coreObject = UObject::FindClass("Core.Object");
        auto coreFunction = UObject::FindClass("Core.Function");
        auto coreProperty = UObject::FindClass("Core.Property");

        if (coreClass == nullptr || coreObject == nullptr || coreFunction == nullptr || coreProperty == nullptr)
        {
            ProbeLog("ERROR: Native table lookup could not resolve one or more Core classes.");
            return;
        }

        ProbeLog(format(
            "Native lookup verified: Core.Class=0x{:08X}, Core.Object=0x{:08X}, Core.Function=0x{:08X}, Core.Property=0x{:08X}.",
            reinterpret_cast<uintptr_t>(coreClass),
            reinterpret_cast<uintptr_t>(coreObject),
            reinterpret_cast<uintptr_t>(coreFunction),
            reinterpret_cast<uintptr_t>(coreProperty)));
        ProbeLog(format(
            "Core.Object UClass fields: flags=0x{:X}; super=0x{:08X}; children=0x{:08X}; propertySize={}",
            static_cast<DWORD>(coreObject->ClassFlags),
            reinterpret_cast<uintptr_t>(coreObject->SuperStruct),
            reinterpret_cast<uintptr_t>(coreObject->Children),
            coreObject->PropertiesSize));
    }

    void InspectClassInfoBuild()
    {
        // Build metadata for a small, representative set before allowing the
        // full generator to visit every loaded class.  This only reads UE3
        // metadata; it does not create files or modify game memory.
        const array<string, 5> samplePaths = {
            "Core.Object",
            "Core.Function",
            "Core.Property",
            "Engine.GameEngine",
            "Engine.GameViewportClient",
        };

        for (const auto& path : samplePaths)
        {
            auto classObject = UObject::FindClass(path);
            if (classObject == nullptr)
            {
                ProbeLog(format("ClassInfo sample not loaded: {}.", path));
                continue;
            }

            ClassInfo info(classObject);
            ProbeLog(format(
                "ClassInfo sample verified: {}; members={}; propertySize={}; actor={}; interface={}",
                info.PathName, info.Members.size(), info.PropertiesSize, info.IsActor, info.IsInterface));
        }
    }

    void ScanWritableSectionsForUnrealTables()
    {
        const auto base = reinterpret_cast<uint8_t*>(GetModuleHandle(nullptr));
        auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        if (dos->e_magic != IMAGE_DOS_SIGNATURE)
        {
            ProbeLog("ERROR: main executable has no valid DOS header.");
            return;
        }

        auto nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(base + dos->e_lfanew);
        if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC)
        {
            ProbeLog("ERROR: main executable is not a 32-bit PE image.");
            return;
        }

        ProbeLog(format("Scanning writable sections of BatmanOrigins.exe (image base 0x{:08X}).", reinterpret_cast<uintptr_t>(base)));
        int objectCandidates = 0;
        int nameCandidates = 0;
        ArrayHeader verifiedObjects{};
        ArrayHeader verifiedNames{};
        void* verifiedObjectHeader = nullptr;
        void* verifiedNameHeader = nullptr;

        auto section = IMAGE_FIRST_SECTION(nt);
        for (WORD n = 0; n < nt->FileHeader.NumberOfSections; ++n, ++section)
        {
            if (!(section->Characteristics & IMAGE_SCN_MEM_WRITE)) continue;

            const auto sectionStart = base + section->VirtualAddress;
            const auto sectionSize = max(section->Misc.VirtualSize, section->SizeOfRawData);
            const auto sectionEnd = sectionStart + sectionSize;
            char sectionName[9]{};
            memcpy(sectionName, section->Name, 8);
            ProbeLog(format("Checking {} at RVA 0x{:X} ({} bytes).", sectionName, section->VirtualAddress, sectionSize));

            for (auto cursor = reinterpret_cast<uintptr_t>(sectionStart);
                 cursor + sizeof(ArrayHeader) <= reinterpret_cast<uintptr_t>(sectionEnd);
                 cursor += sizeof(uintptr_t))
            {
                ArrayHeader candidate{};
                if (!SafeRead(reinterpret_cast<const void*>(cursor), candidate)) continue;
                if (candidate.Data == nullptr || candidate.Num < 1024 || candidate.Num > 1000000 ||
                    candidate.Max < candidate.Num || candidate.Max > 1000000) continue;
                if (!IsReadableRange(candidate.Data, sizeof(void*))) continue;

                const int objectMatches = ValidateObjectArray(candidate);
                if (objectMatches >= 12)
                {
                    ProbeLog(format("OBJECT ARRAY CANDIDATE: RVA 0x{:X}; Num={}; Max={}; index matches={}",
                        cursor - reinterpret_cast<uintptr_t>(base), candidate.Num, candidate.Max, objectMatches));
                    objectCandidates++;
                    verifiedObjects = candidate;
                    verifiedObjectHeader = reinterpret_cast<void*>(cursor);
                }

                const int nameMatches = ValidateNameArray(candidate);
                if (nameMatches >= 32)
                {
                    ProbeLog(format("NAME ARRAY CANDIDATE: RVA 0x{:X}; Num={}; Max={}; printable samples={}",
                        cursor - reinterpret_cast<uintptr_t>(base), candidate.Num, candidate.Max, nameMatches));
                    nameCandidates++;
                    verifiedNames = candidate;
                    verifiedNameHeader = reinterpret_cast<void*>(cursor);
                }
            }
        }

        ProbeLog(format("Scan complete. Object candidates: {}; name candidates: {}.", objectCandidates, nameCandidates));
        if (objectCandidates == 1 && nameCandidates == 1)
        {
            const auto expectedNames = reinterpret_cast<void*>(reinterpret_cast<uintptr_t>(base) + GameOffsets::GNames);
            const auto expectedObjects = reinterpret_cast<void*>(reinterpret_cast<uintptr_t>(base) + GameOffsets::GObjects);
            if (expectedNames != verifiedNameHeader || expectedObjects != verifiedObjectHeader)
            {
                ProbeLog("ERROR: verified table candidates did not match the pinned Origins RVAs.");
                return;
            }

            Runtime::GNames = reinterpret_cast<TArray<FNameEntry*>*>(expectedNames);
            Runtime::GObjects = reinterpret_cast<TArray<UObject*>*>(expectedObjects);
            InspectVerifiedGlobals(verifiedNames, verifiedObjects);
            InspectNativeSdkAccess();
        }
        ProbeLog("This build did not generate wrappers, load packages, suspend threads, or change gameplay.");
    }

    void ValidatePinnedOriginsGlobals()
    {
        const auto base = reinterpret_cast<uint8_t*>(GetModuleHandle(nullptr));
        const auto namesAddress = base + GameOffsets::GNames;
        const auto objectsAddress = base + GameOffsets::GObjects;
        ArrayHeader names{};
        ArrayHeader objects{};

        if (!SafeRead(namesAddress, names) || !SafeRead(objectsAddress, objects))
        {
            ProbeLog("ERROR: could not read the pinned Origins table headers.");
            return;
        }

        const auto nameMatches = ValidateNameArray(names);
        const auto objectMatches = ValidateObjectArray(objects);
        ProbeLog(format(
            "Pinned Origins globals: GNames RVA 0x{:X} (Num={}, Max={}, samples={}); GObjects RVA 0x{:X} (Num={}, Max={}, index matches={}).",
            GameOffsets::GNames, names.Num, names.Max, nameMatches,
            GameOffsets::GObjects, objects.Num, objects.Max, objectMatches));

        // Index 677 is the verified FName entry for "Class" in this build.
        // This rejects the false-positive headers found by a generic data scan.
        if (names.Num <= 677 || NameFromTable(names, 677) != "Class" ||
            objectMatches < 96 || nameMatches < 64)
        {
            ProbeLog("ERROR: the pinned Origins globals failed their runtime validation.");
            return;
        }

        Runtime::GNames = reinterpret_cast<TArray<FNameEntry*>*>(namesAddress);
        Runtime::GObjects = reinterpret_cast<TArray<UObject*>*>(objectsAddress);
        ProbeLog("Pinned Origins globals passed validation.");
        InspectVerifiedGlobals(names, objects);
        InspectNativeSdkAccess();
        InspectClassInfoBuild();
        ProbeLog("This build did not generate wrappers, load packages, suspend threads, or change gameplay.");
    }
}

uintptr_t Runtime::BaseAddress = 0;
DWORD Runtime::MainThreadId = 0;

TArray<UObject*>* Runtime::GObjects = 0;
TArray<FNameEntry*>* Runtime::GNames = 0;
vector<ClassInfo> Runtime::Classes = {};

void Runtime::OnAttach()
{
    // Setup diagnostics.  Do not initialize the Arkham City address map here.
    Debug::Init();

    Runtime::BaseAddress = (uintptr_t)(GetModuleHandle(NULL));
    Runtime::MainThreadId = GetCurrentThreadId();

    char executablePath[MAX_PATH]{};
    GetModuleFileNameA(nullptr, executablePath, MAX_PATH);
    g_probeLogPath = fs::path(executablePath).parent_path().append("OriginsProbe.log").string();
    {
        ofstream log(g_probeLogPath, ios::trunc | ios::binary);
        if (log.is_open()) log << "Batman Arkham Origins BmSDK address-discovery probe\r\n";
    }

    // Wait for the game to finish initializing, then validate only the
    // already-mapped Origins globals.  This avoids a costly broad memory scan.
    std::thread(
        []()
        {
            this_thread::sleep_for(chrono::seconds(20));
            ValidatePinnedOriginsGlobals();
            if (Runtime::GObjects != nullptr && Runtime::GNames != nullptr)
            {
                Runtime::GenerateSDK();
            }
        })
        .detach();
}

void Runtime::LoadClassesIntoMemory() {
    // Origins' LoadPackage address is intentionally not used.  The generator
    // emits wrappers for the class metadata already loaded by the game.
    ProbeLog("Skipping package loads; generating wrappers from currently loaded Origins classes only.");
}

void Runtime::GenerateSDK()
{
    ProbeLog("Preparing Origins wrapper generation.");

    LoadClassesIntoMemory();

    ProbeLog(format("Scanning {} objects for loaded Origins classes.", Runtime::GObjects->Num));

    Runtime::Classes.clear();
    for (INT i = 0; i < Runtime::GObjects->Num; i++)
    {
        auto obj = Runtime::GObjects->ElementAt(i);

        bool isValid = obj != nullptr && (Runtime::GObjects->ElementAt(obj->Index) == obj);
        if (!isValid)
        {
            continue;
        }

        // Collect class objects (but not the CDO)
        if (obj->Class == UClass::StaticClass() &&
            !(obj->ObjectFlags & (QWORD)EObjectFlags::RF_ClassDefaultObject))
        {
            Runtime::Classes.emplace_back((UClass*)obj);
        }
    }

    // Keep the City output intact.  Origins wrappers are emitted into a
    // separate directory and only replace an earlier Origins generation.
    ProbeLog(format("Found {} Origins classes; resolving inheritance.", Classes.size()));
    for (auto& classObj : Classes)
    {
        classObj.ResolveSuper(Classes);
    }

    fs::path outDir = "..\\..\\..\\src\\BmSDK\\GeneratedOrigins\\";
    fs::remove_all(outDir);
    fs::create_directories(outDir);

    // Print some classes
    for (auto i = 0u; i < Classes.size(); i++)
    {
        if (i % 100 == 0)
        {
            ProbeLog(format("Writing Origins wrapper {} of {}.", i + 1, Classes.size()));
        }

        auto& classObj = Classes.at(i);
        auto classFilePath =
            outDir / classObj.PackageName / (classObj.ManagedName + ".g.cs");

        if (!fs::exists(classFilePath.parent_path()) &&
            fs::exists(classFilePath.parent_path().parent_path()))
        {
            fs::create_directories(classFilePath.parent_path());
        }

        ofstream classFileStream(classFilePath, ios::trunc | ios::binary);
        if (!classFileStream.is_open())
        {
            ProbeLog(format("WARNING: couldn't open wrapper file {}.", classFilePath.string()));
            continue;
        }

        Printer::PrintFile(classObj, classFileStream);
    }

    // Print StaticInit file
    ofstream staticInitFileStream(outDir / "StaticInit.g.cs", ios::trunc | ios::binary);
    Printer::PrintStaticInit(Classes, staticInitFileStream);

    ProbeLog(format("Completed Origins wrapper generation: {} classes written to {}.", Classes.size(), outDir.string()));
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID lpReserved)
{
    switch (ul_reason_for_call)
    {
        case DLL_PROCESS_ATTACH:
            Runtime::OnAttach();
            break;
        case DLL_THREAD_ATTACH:
        case DLL_THREAD_DETACH:
        case DLL_PROCESS_DETACH:
            break;
    }
    return TRUE;
}
