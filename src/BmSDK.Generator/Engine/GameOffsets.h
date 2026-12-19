#pragma once

class GameOffsets
{
private:
    GameOffsets() = delete;

public:
    // Batman: Arkham Origins (BatmanOrigins.exe SHA-256
    // 1C373ED6EDD3F5D42B097FCB2FC592811671B6F7D54B764B043B01E47871E5C2).
    // Both globals were located and runtime-validated by OriginsProbe.
    static const uintptr_t GObjects = 0x14B1ACC;
    static const uintptr_t GNames = 0x14B1A98;
    static const uintptr_t StaticFindObject = 0x8ED20;
    static const uintptr_t LoadPackage = 0x9FCA0;
    static const uintptr_t CollectGarbage = 0xAF0C0;
};
