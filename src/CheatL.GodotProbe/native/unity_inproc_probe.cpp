// SPDX-License-Identifier: GPL-3.0-or-later
// Mono reflection is disabled. Returning without entering the runtime prevents lock leaks.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stddef.h>
#include <string.h>

static constexpr uint32_t UP_MAGIC = 0x50554C43u; // 'CLUP'
static constexpr uint32_t UP_VERSION = 1u;
static constexpr uint32_t UP_MAX_ENTRIES = 512u;

static constexpr uint32_t UP_RUNTIME_NONE = 0u;
static constexpr uint32_t UP_RUNTIME_MONO = 1u;
static constexpr uint32_t UP_RUNTIME_IL2CPP = 2u;

static constexpr uint32_t UP_STATUS_COMPLETED = 1u << 0;
static constexpr uint32_t UP_STATUS_SUCCESS = 1u << 1;
static constexpr uint32_t UP_STATUS_NO_RUNTIME = 1u << 2;
static constexpr uint32_t UP_STATUS_MISSING_EXPORTS = 1u << 3;
static constexpr uint32_t UP_STATUS_EXCEPTION = 1u << 4;
static constexpr uint32_t UP_STATUS_TRUNCATED = 1u << 5;
static constexpr uint32_t UP_STATUS_MONO_DISABLED = 1u << 6;

static constexpr uint8_t UP_KIND_STATIC_SCALAR = 1u;
static constexpr uint8_t UP_KIND_SINGLETON_SCALAR = 2u;
static constexpr uint8_t UP_KIND_NESTED_SCALAR = 3u;

static constexpr uint16_t CLR_FIELD_STATIC = 0x0010u;
static constexpr uint16_t CLR_FIELD_INITONLY = 0x0020u;
static constexpr uint16_t CLR_FIELD_LITERAL = 0x0040u;

static constexpr uint8_t CLR_TYPE_BOOLEAN = 0x02u;
static constexpr uint8_t CLR_TYPE_I4 = 0x08u;
static constexpr uint8_t CLR_TYPE_U4 = 0x09u;
static constexpr uint8_t CLR_TYPE_I8 = 0x0Au;
static constexpr uint8_t CLR_TYPE_U8 = 0x0Bu;
static constexpr uint8_t CLR_TYPE_R4 = 0x0Cu;
static constexpr uint8_t CLR_TYPE_R8 = 0x0Du;
static constexpr uint8_t CLR_TYPE_CLASS = 0x12u;
static constexpr uint8_t CLR_TYPE_GENERICINST = 0x15u;

#pragma pack(push, 8)
struct UnityProbeEntry
{
    uint64_t fieldAddress;
    uint64_t ownerAddress;
    uint64_t guardAddress;
    uint64_t guardExpected;
    uint64_t staticSlotAddress;
    uint32_t fieldOffset;
    uint8_t valueType;
    uint8_t entryKind;
    uint16_t fieldFlags;
    char imageName[36];
    char className[56];
    char fieldName[56];
    char singletonName[40];
    char reserved[20];
};

struct UnityProbeShared
{
    uint32_t magic;
    uint32_t version;
    uint32_t runtimeKind;
    uint32_t statusFlags;
    uint32_t assemblyCount;
    uint32_t classCount;
    uint32_t entryCount;
    uint32_t diagCode;
    uint64_t moduleBase;
    char runtimeModule[24];
    UnityProbeEntry entries[UP_MAX_ENTRIES];
};
#pragma pack(pop)

static_assert(sizeof(UnityProbeEntry) == 256, "UnityProbeEntry size must be 256 bytes");
static_assert(offsetof(UnityProbeShared, entries) == 64, "UnityProbeShared header size must be 64 bytes");
static_assert(sizeof(UnityProbeShared) == 64 + UP_MAX_ENTRIES * 256, "UnityProbeShared total size mismatch");

// ---------- Minimal string helpers (zero CRT heap allocations) ----------

static void CopyStr(char* dst, size_t dstCap, const char* src)
{
    if (!dst || dstCap == 0) return;
    if (!src) { dst[0] = '\0'; return; }
    size_t i = 0;
    for (; i + 1 < dstCap && src[i] != '\0'; ++i)
        dst[i] = src[i];
    dst[i] = '\0';
}

static void CopyJoinedStr(char* dst, size_t dstCap, const char* a, const char* b)
{
    if (!dst || dstCap == 0) return;
    size_t i = 0;
    if (a)
    {
        for (size_t j = 0; a[j] != '\0' && i + 1 < dstCap; ++j)
            dst[i++] = a[j];
    }
    if (b && b[0] != '\0' && i + 2 < dstCap)
    {
        if (i > 0) dst[i++] = '.';
        for (size_t j = 0; b[j] != '\0' && i + 1 < dstCap; ++j)
            dst[i++] = b[j];
    }
    dst[i] = '\0';
}

static char ToLowerAscii(char c)
{
    return (c >= 'A' && c <= 'Z') ? static_cast<char>(c + ('a' - 'A')) : c;
}

static bool StartsWithI(const char* s, const char* prefix)
{
    if (!s || !prefix) return false;
    while (*prefix)
    {
        if (ToLowerAscii(*s) != ToLowerAscii(*prefix)) return false;
        ++s;
        ++prefix;
    }
    return true;
}

static bool ContainsI(const char* s, const char* needle)
{
    if (!s || !needle || !*needle) return false;
    for (const char* p = s; *p; ++p)
    {
        const char* a = p;
        const char* b = needle;
        while (*a && *b && ToLowerAscii(*a) == ToLowerAscii(*b)) { ++a; ++b; }
        if (!*b) return true;
    }
    return false;
}

static bool IsValidUserPtr(uint64_t addr)
{
    return addr >= 0x10000ULL && addr < 0x00007FFFFFFFFFFFULL;
}

static bool IsScalarType(uint8_t t)
{
    return t == CLR_TYPE_BOOLEAN || t == CLR_TYPE_I4 || t == CLR_TYPE_U4
        || t == CLR_TYPE_I8 || t == CLR_TYPE_U8 || t == CLR_TYPE_R4 || t == CLR_TYPE_R8;
}

static bool IsFrameworkAssembly(const char* name)
{
    if (!name || !*name) return true;
    static const char* const kPrefixes[] = {
        "mscorlib", "System", "Mono.", "netstandard", "Microsoft.", "Windows.",
        "UnityEngine", "Unity.", "TMPro", "Newtonsoft", "Rewired", "FMOD",
        "Spine", "DOTween", "Cinemachine", "Steamworks", "AstarPathfindingProject",
        "com.", "Sirenix", "I18N", "Accessibility", "Boo.", "UnityScript"
    };
    for (const char* p : kPrefixes)
    {
        if (StartsWithI(name, p)) return true;
    }
    return false;
}

static bool IsNoiseNamespace(const char* ns)
{
    if (!ns || !*ns) return false;
    static const char* const kPrefixes[] = {
        "System", "Microsoft", "Mono", "UnityEngine", "Unity", "TMPro",
        "DG.Tweening", "Cinemachine", "Spine", "FMOD", "Steamworks", "Newtonsoft"
    };
    for (const char* p : kPrefixes)
    {
        if (StartsWithI(ns, p)) return true;
    }
    return false;
}

static bool IsCompilerGeneratedName(const char* name)
{
    if (!name || !*name) return true;
    for (const char* p = name; *p; ++p)
    {
        if (*p == '<' || *p == '>' || *p == '$' || *p == '`') return true;
    }
    return false;
}

static bool IsVisualAudioNoiseField(const char* name)
{
    if (!name || !*name) return true;
    static const char* const kNoise[] = {
        "sound", "audio", "music", "sfx", "bgm", "shader", "sprite", "prefab",
        "animator", "texture", "material", "particle", "gizmo", "renderer",
        "vignette", "chromatic", "tooltip", "cursor", "font"
    };
    for (const char* n : kNoise)
    {
        if (ContainsI(name, n)) return true;
    }
    return false;
}

static bool SafeReadU64(uint64_t addr, uint64_t* outVal)
{
    if (!IsValidUserPtr(addr) || !outVal) return false;
    __try
    {
        *outVal = *reinterpret_cast<const volatile uint64_t*>(static_cast<uintptr_t>(addr));
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        return false;
    }
}

static bool SafeReadCheckByte(uint64_t addr)
{
    if (!IsValidUserPtr(addr)) return false;
    __try
    {
        volatile uint8_t b = *reinterpret_cast<const volatile uint8_t*>(static_cast<uintptr_t>(addr));
        (void)b;
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        return false;
    }
}

static void EmitEntry(
    UnityProbeShared* shared,
    uint64_t fieldAddr,
    uint64_t ownerAddr,
    uint64_t guardAddr,
    uint64_t guardExpected,
    uint64_t staticSlotAddr,
    uint32_t fieldOffset,
    uint8_t valueType,
    uint8_t entryKind,
    uint16_t fieldFlags,
    const char* imageName,
    const char* className,
    const char* fieldName,
    const char* singletonName)
{
    if (!shared || !IsValidUserPtr(fieldAddr) || !SafeReadCheckByte(fieldAddr))
        return;

    // Deduplicate by exact fieldAddress + valueType
    uint32_t count = shared->entryCount;
    for (uint32_t i = 0; i < count; ++i)
    {
        if (shared->entries[i].fieldAddress == fieldAddr && shared->entries[i].valueType == valueType)
            return;
    }
    if (count >= UP_MAX_ENTRIES)
    {
        shared->statusFlags |= UP_STATUS_TRUNCATED;
        return;
    }

    UnityProbeEntry& e = shared->entries[count];
    memset(&e, 0, sizeof(e));
    e.fieldAddress = fieldAddr;
    e.ownerAddress = ownerAddr;
    e.guardAddress = guardAddr;
    e.guardExpected = guardExpected;
    e.staticSlotAddress = staticSlotAddr;
    e.fieldOffset = fieldOffset;
    e.valueType = valueType;
    e.entryKind = entryKind;
    e.fieldFlags = fieldFlags;
    CopyStr(e.imageName, sizeof(e.imageName), imageName);
    CopyStr(e.className, sizeof(e.className), className);
    CopyStr(e.fieldName, sizeof(e.fieldName), fieldName);
    CopyStr(e.singletonName, sizeof(e.singletonName), singletonName);
    shared->entryCount = count + 1u;
}

template <typename T>
static bool ResolveProc(HMODULE mod, const char* name, T& outFn)
{
    outFn = reinterpret_cast<T>(GetProcAddress(mod, name));
    return outFn != nullptr;
}

// ---------- IL2CPP Runtime Probe ----------

struct Il2CppApi
{
    void* (*domain_get)();
    void* (*thread_attach)(void* domain);
    void (*thread_detach)(void* thread);
    void** (*domain_get_assemblies)(const void* domain, size_t* size);
    const void* (*assembly_get_image)(const void* assembly);
    const char* (*image_get_name)(const void* image);
    size_t (*image_get_class_count)(const void* image);
    void* (*image_get_class)(const void* image, size_t index);
    const char* (*class_get_name)(void* klass);
    const char* (*class_get_namespace)(void* klass);
    void* (*class_get_parent)(void* klass);
    int (*class_is_enum)(const void* klass);
    int (*class_is_valuetype)(const void* klass);
    void* (*class_get_fields)(void* klass, void** iter);
    const char* (*field_get_name)(void* field);
    int (*field_get_flags)(void* field);
    size_t (*field_get_offset)(void* field);
    const void* (*field_get_type)(void* field);
    int (*type_get_type)(const void* type);
    void* (*class_from_type)(const void* type);
    void* (*object_get_class)(void* obj);
    void (*field_static_get_value)(void* field, void* value);
    void* (*class_get_static_field_data)(void* klass);
};

static void WalkIl2CppInstanceFields(
    const Il2CppApi& api,
    UnityProbeShared* shared,
    const char* imageName,
    void* klass,
    uint64_t objAddr,
    uint64_t objKlassAddr,
    uint64_t staticSlotAddr,
    const char* singletonPath,
    int depth)
{
    if (!klass || !IsValidUserPtr(objAddr) || shared->entryCount >= UP_MAX_ENTRIES)
        return;

    void* curClass = klass;
    for (int hop = 0; hop < 3 && curClass != nullptr; ++hop)
    {
        const char* cName = api.class_get_name(curClass);
        const char* cNs = api.class_get_namespace ? api.class_get_namespace(curClass) : "";
        if (!cName || IsCompilerGeneratedName(cName) || IsNoiseNamespace(cNs))
            break;

        void* iter = nullptr;
        int fieldGuard = 0;
        while (fieldGuard++ < 256 && shared->entryCount < UP_MAX_ENTRIES)
        {
            void* field = api.class_get_fields(curClass, &iter);
            if (!field) break;

            int flags = api.field_get_flags(field);
            if ((flags & (CLR_FIELD_STATIC | CLR_FIELD_LITERAL)) != 0)
                continue;

            const char* fName = api.field_get_name(field);
            if (!fName || IsCompilerGeneratedName(fName) || IsVisualAudioNoiseField(fName))
                continue;

            size_t fOff = api.field_get_offset(field);
            if (fOff < 16u || fOff > 0x4000u)
                continue;

            const void* fType = api.field_get_type(field);
            if (!fType) continue;
            uint8_t tKind = static_cast<uint8_t>(api.type_get_type(fType));

            if (IsScalarType(tKind))
            {
                EmitEntry(
                    shared,
                    objAddr + fOff,
                    objAddr,
                    objAddr,
                    objKlassAddr,
                    staticSlotAddr,
                    static_cast<uint32_t>(fOff),
                    tKind,
                    depth == 0 ? UP_KIND_SINGLETON_SCALAR : UP_KIND_NESTED_SCALAR,
                    static_cast<uint16_t>(flags & 0xFFFFu),
                    imageName,
                    cName,
                    fName,
                    singletonPath);
            }
            else if (depth == 0 && (tKind == CLR_TYPE_CLASS || tKind == CLR_TYPE_GENERICINST))
            {
                void* declClass = api.class_from_type ? api.class_from_type(fType) : nullptr;
                if (tKind == CLR_TYPE_GENERICINST)
                {
                    if (!declClass || !api.class_is_valuetype || api.class_is_valuetype(declClass)
                        || (api.class_is_enum && api.class_is_enum(declClass)))
                        continue;
                }
                else if (declClass && ((api.class_is_valuetype && api.class_is_valuetype(declClass))
                    || (api.class_is_enum && api.class_is_enum(declClass))))
                {
                    continue;
                }
                uint64_t childPtr = 0;
                uint64_t childKlassPtr = 0;
                if (SafeReadU64(objAddr + fOff, &childPtr) && IsValidUserPtr(childPtr) && childPtr != objAddr
                    && SafeReadU64(childPtr, &childKlassPtr) && IsValidUserPtr(childKlassPtr))
                {
                    void* childKlass = nullptr;
                    if (api.object_get_class)
                        childKlass = api.object_get_class(reinterpret_cast<void*>(static_cast<uintptr_t>(childPtr)));
                    if (!childKlass)
                        childKlass = declClass;
                    if (childKlass
                        && (!api.class_is_enum || !api.class_is_enum(childKlass))
                        && (!api.class_is_valuetype || !api.class_is_valuetype(childKlass)))
                    {
                        char nestedPath[40];
                        CopyJoinedStr(nestedPath, sizeof(nestedPath), singletonPath, fName);
                        WalkIl2CppInstanceFields(api, shared, imageName, childKlass, childPtr, childKlassPtr, objAddr + fOff, nestedPath, 1);
                    }
                }
            }
        }
        curClass = api.class_get_parent ? api.class_get_parent(curClass) : nullptr;
    }
}

static bool RunIl2CppProbe(HMODULE hIl2Cpp, UnityProbeShared* shared)
{
    Il2CppApi api = {};
    bool ok = true;
    ok &= ResolveProc(hIl2Cpp, "il2cpp_domain_get", api.domain_get);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_domain_get_assemblies", api.domain_get_assemblies);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_assembly_get_image", api.assembly_get_image);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_image_get_name", api.image_get_name);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_image_get_class_count", api.image_get_class_count);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_image_get_class", api.image_get_class);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_class_get_name", api.class_get_name);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_class_get_fields", api.class_get_fields);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_field_get_name", api.field_get_name);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_field_get_flags", api.field_get_flags);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_field_get_offset", api.field_get_offset);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_field_get_type", api.field_get_type);
    ok &= ResolveProc(hIl2Cpp, "il2cpp_type_get_type", api.type_get_type);

    ResolveProc(hIl2Cpp, "il2cpp_thread_attach", api.thread_attach);
    ResolveProc(hIl2Cpp, "il2cpp_thread_detach", api.thread_detach);
    ResolveProc(hIl2Cpp, "il2cpp_class_get_namespace", api.class_get_namespace);
    ResolveProc(hIl2Cpp, "il2cpp_class_get_parent", api.class_get_parent);
    ResolveProc(hIl2Cpp, "il2cpp_class_is_enum", api.class_is_enum);
    ResolveProc(hIl2Cpp, "il2cpp_class_is_valuetype", api.class_is_valuetype);
    ResolveProc(hIl2Cpp, "il2cpp_class_from_type", api.class_from_type);
    ResolveProc(hIl2Cpp, "il2cpp_object_get_class", api.object_get_class);
    ResolveProc(hIl2Cpp, "il2cpp_field_static_get_value", api.field_static_get_value);
    ResolveProc(hIl2Cpp, "il2cpp_class_get_static_field_data", api.class_get_static_field_data);

    if (!ok || (!api.field_static_get_value && !api.class_get_static_field_data))
    {
        shared->statusFlags |= UP_STATUS_MISSING_EXPORTS;
        shared->diagCode = 201u;
        return false;
    }

    void* domain = nullptr;
    void* thread = nullptr;
    __try
    {
        domain = api.domain_get();
        if (!domain)
        {
            shared->diagCode = 202u;
            return false;
        }
        if (api.thread_attach)
            thread = api.thread_attach(domain);

        size_t asmCount = 0;
        void** assemblies = api.domain_get_assemblies(domain, &asmCount);
        if (!assemblies || asmCount == 0)
        {
            shared->diagCode = 203u;
            return false;
        }
        if (asmCount > 512) asmCount = 512;

        for (size_t a = 0; a < asmCount && shared->entryCount < UP_MAX_ENTRIES; ++a)
        {
            if (!assemblies[a]) continue;
            const void* image = api.assembly_get_image(assemblies[a]);
            if (!image) continue;
            const char* imgName = api.image_get_name(image);
            if (!imgName || IsFrameworkAssembly(imgName))
                continue;

            shared->assemblyCount++;
            size_t clsCount = api.image_get_class_count(image);
            if (clsCount > 4096) clsCount = 4096;

            for (size_t c = 0; c < clsCount && shared->entryCount < UP_MAX_ENTRIES; ++c)
            {
                void* klass = api.image_get_class(image, c);
                if (!klass) continue;
                if (api.class_is_enum && api.class_is_enum(klass))
                    continue;

                const char* cName = api.class_get_name(klass);
                const char* cNs = api.class_get_namespace ? api.class_get_namespace(klass) : "";
                if (!cName || IsCompilerGeneratedName(cName) || IsNoiseNamespace(cNs))
                    continue;

                shared->classCount++;
                void* staticData = api.class_get_static_field_data ? api.class_get_static_field_data(klass) : nullptr;
                uint64_t staticBase = (staticData && IsValidUserPtr(reinterpret_cast<uint64_t>(staticData)))
                    ? reinterpret_cast<uint64_t>(staticData)
                    : 0ULL;

                void* iter = nullptr;
                int fieldGuard = 0;
                while (fieldGuard++ < 256 && shared->entryCount < UP_MAX_ENTRIES)
                {
                    void* field = api.class_get_fields(klass, &iter);
                    if (!field) break;

                    int flags = api.field_get_flags(field);
                    if ((flags & CLR_FIELD_STATIC) == 0 || (flags & CLR_FIELD_LITERAL) != 0)
                        continue;

                    const char* fName = api.field_get_name(field);
                    if (!fName || IsCompilerGeneratedName(fName) || IsVisualAudioNoiseField(fName))
                        continue;

                    size_t fOff = api.field_get_offset(field);
                    if (fOff > 0x10000u)
                        continue;

                    const void* fType = api.field_get_type(field);
                    if (!fType) continue;
                    uint8_t tKind = static_cast<uint8_t>(api.type_get_type(fType));

                    if (IsScalarType(tKind) && staticBase != 0 && (flags & CLR_FIELD_INITONLY) == 0)
                    {
                        EmitEntry(
                            shared,
                            staticBase + fOff,
                            staticBase,
                            0,
                            0,
                            staticBase + fOff,
                            static_cast<uint32_t>(fOff),
                            tKind,
                            UP_KIND_STATIC_SCALAR,
                            static_cast<uint16_t>(flags & 0xFFFFu),
                            imgName,
                            cName,
                            fName,
                            "");
                    }
                    else if (tKind == CLR_TYPE_CLASS || tKind == CLR_TYPE_GENERICINST)
                    {
                        void* declClass = api.class_from_type ? api.class_from_type(fType) : nullptr;
                        if (tKind == CLR_TYPE_GENERICINST)
                        {
                            if (!declClass || !api.class_is_valuetype || api.class_is_valuetype(declClass)
                                || (api.class_is_enum && api.class_is_enum(declClass)))
                                continue;
                        }
                        else if (declClass && ((api.class_is_valuetype && api.class_is_valuetype(declClass))
                            || (api.class_is_enum && api.class_is_enum(declClass))))
                        {
                            continue;
                        }
                        uint64_t instPtr = 0;
                        uint64_t slotAddr = staticBase != 0 ? (staticBase + fOff) : 0ULL;
                        if (slotAddr != 0)
                            SafeReadU64(slotAddr, &instPtr);
                        if (!IsValidUserPtr(instPtr) && api.field_static_get_value)
                        {
                            void* rawPtr = nullptr;
                            api.field_static_get_value(field, &rawPtr);
                            instPtr = reinterpret_cast<uint64_t>(rawPtr);
                        }
                        uint64_t instKlassPtr = 0;
                        if (IsValidUserPtr(instPtr) && SafeReadU64(instPtr, &instKlassPtr) && IsValidUserPtr(instKlassPtr))
                        {
                            void* instKlass = nullptr;
                            if (api.object_get_class)
                                instKlass = api.object_get_class(reinterpret_cast<void*>(static_cast<uintptr_t>(instPtr)));
                            if (!instKlass)
                                instKlass = declClass;
                            if (instKlass
                                && (!api.class_is_enum || !api.class_is_enum(instKlass))
                                && (!api.class_is_valuetype || !api.class_is_valuetype(instKlass)))
                                WalkIl2CppInstanceFields(api, shared, imgName, instKlass, instPtr, instKlassPtr, slotAddr, fName, 0);
                        }
                    }
                }
            }
        }
        shared->statusFlags |= UP_STATUS_SUCCESS;
        return true;
    }
    __finally
    {
        if (thread && api.thread_detach)
        {
            api.thread_detach(thread);
        }
    }
}

static void ExecuteProbeInner(UnityProbeShared* shared)
{
    static const wchar_t* const kMonoNamesW[] = {
        L"mono-2.0-bdwgc.dll", L"mono-2.0.dll", L"mono.dll", L"mono-2.0-boehm.dll", L"mono-2.0-sgen.dll"
    };
    static const char* const kMonoNamesA[] = {
        "mono-2.0-bdwgc.dll", "mono-2.0.dll", "mono.dll", "mono-2.0-boehm.dll", "mono-2.0-sgen.dll"
    };

    for (size_t i = 0; i < sizeof(kMonoNamesW) / sizeof(kMonoNamesW[0]); ++i)
    {
        HMODULE hMono = GetModuleHandleW(kMonoNamesW[i]);
        if (hMono)
        {
            shared->runtimeKind = UP_RUNTIME_MONO;
            shared->moduleBase = reinterpret_cast<uint64_t>(hMono);
            CopyStr(shared->runtimeModule, sizeof(shared->runtimeModule), kMonoNamesA[i]);
            // Even class enumeration or obtaining a vtable can initialize types and take
            // runtime-owned locks. SEH cannot release them. Do not bind any Mono export.
            shared->entryCount = 0;
            shared->statusFlags = UP_STATUS_MONO_DISABLED;
            shared->diagCode = 2u;
            return;
        }
    }

    HMODULE hIl2Cpp = GetModuleHandleW(L"GameAssembly.dll");
    if (hIl2Cpp)
    {
        shared->runtimeKind = UP_RUNTIME_IL2CPP;
        shared->moduleBase = reinterpret_cast<uint64_t>(hIl2Cpp);
        CopyStr(shared->runtimeModule, sizeof(shared->runtimeModule), "GameAssembly.dll");
        RunIl2CppProbe(hIl2Cpp, shared);
        return;
    }

    shared->runtimeKind = UP_RUNTIME_NONE;
    shared->statusFlags |= UP_STATUS_NO_RUNTIME;
    shared->diagCode = 1u;
}

static void ExecuteProbeSafely(UnityProbeShared* shared)
{
    __try
    {
        ExecuteProbeInner(shared);
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        shared->statusFlags |= UP_STATUS_EXCEPTION;
        shared->diagCode = 999u;
    }
    shared->statusFlags |= UP_STATUS_COMPLETED;
}

static void FormatPidName(wchar_t* outBuf, size_t cap, const wchar_t* prefix, DWORD pid)
{
    size_t i = 0;
    for (; prefix[i] != L'\0' && i + 1 < cap; ++i)
        outBuf[i] = prefix[i];
    wchar_t digits[16];
    int n = 0;
    DWORD v = pid;
    if (v == 0) digits[n++] = L'0';
    else
    {
        while (v > 0 && n < 15)
        {
            digits[n++] = static_cast<wchar_t>(L'0' + (v % 10));
            v /= 10;
        }
    }
    while (n > 0 && i + 1 < cap)
        outBuf[i++] = digits[--n];
    outBuf[i] = L'\0';
}

static DWORD WINAPI ProbeWorkerThread(LPVOID param)
{
    HMODULE hSelf = static_cast<HMODULE>(param);
    DWORD pid = GetCurrentProcessId();

    wchar_t mapName[96];
    wchar_t evtName[96];
    FormatPidName(mapName, 96, L"Local\\CheatL_UnityProbe_", pid);
    FormatPidName(evtName, 96, L"Local\\CheatL_UnityProbe_Done_", pid);

    HANDLE hMap = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, mapName);
    if (hMap)
    {
        void* view = MapViewOfFile(hMap, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(UnityProbeShared));
        if (view)
        {
            UnityProbeShared* shared = static_cast<UnityProbeShared*>(view);
            if (shared->magic == UP_MAGIC && shared->version == UP_VERSION)
            {
                ExecuteProbeSafely(shared);
            }
            UnmapViewOfFile(view);
        }
        CloseHandle(hMap);
    }

    HANDLE hDone = OpenEventW(EVENT_MODIFY_STATE, FALSE, evtName);
    if (hDone)
    {
        SetEvent(hDone);
        CloseHandle(hDone);
    }

    // Zero lingering DLL or thread footprint in the target process.
    FreeLibraryAndExitThread(hSelf, 0);
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID /*reserved*/)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(hModule);
        HANDLE hThread = CreateThread(nullptr, 0, &ProbeWorkerThread, hModule, 0, nullptr);
        if (!hThread)
            return FALSE;
        CloseHandle(hThread);
    }
    return TRUE;
}
