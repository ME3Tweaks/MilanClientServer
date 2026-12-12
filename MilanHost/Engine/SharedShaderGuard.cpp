#include <vector>

#include <Windows.h>
#include <LESDK/Headers.hpp>
#include "Base/Logger.hpp"
#include "Engine/Hooks.hpp"
#include "Engine/SharedShaderGuard.hpp"


// ! Hook patterns.
// ========================================

// UShaderCache::Load (this, Ar)
#define GLOBAL_USHADERCACHE_LOAD_PHOOK ::LESDK::Address::FromPostHook(/* 48 89 54 24 10 */ "55 53 56 57 41 54 41 55 41 56 41 57 48 8D 6C 24 E1 48 81 EC D8 00 00 00 48 C7 45 FF FE FF FF FF 48 8B F2 4C 8B E9")

// FShader::Release: at zero refs removes the shader from its type's GUID map, then frees it
#define GLOBAL_FSHADER_RELEASE_PHOOK ::LESDK::Address::FromPostHook(/* 40 57 48 83 EC */ "20 83 41 74 FF 48 8B F9 0F 85 ?? ?? ?? ?? 48 89 5C 24 30 48 8D 51 64 48 8B 59 5C")


namespace SharedShaderGuard
{
    namespace
    {
        using t_UShaderCache_Load = void(UObject* Cache, void* Ar);
        t_UShaderCache_Load* UShaderCache_Load_orig = nullptr;

        using t_FShader_Release = void(void* Shader);
        t_FShader_Release* FShader_Release_orig = nullptr;

        // FShader ref count (AddRef/Release use +0x74)
        constexpr size_t k_shaderRefCountOffset = 0x74;

        int g_loadDepth = 0;
        DWORD g_loadThread = 0;
        std::vector<void*> g_heldShaders{};

        void UShaderCache_Load_hook(UObject* Cache, void* Ar)
        {
            // Track load depth
            if (g_loadDepth++ == 0)
            {
                g_loadThread = GetCurrentThreadId();
            }
            UShaderCache_Load_orig(Cache, Ar);
            if (--g_loadDepth > 0)
            {
                return;
            }

            // No more load depth - release shaders we stalled from dropping
            std::vector<void*> Held{};
            Held.swap(g_heldShaders);
            for (void* const Shader : Held)
            {
                FShader_Release_orig(Shader);
            }
            if (!Held.empty())
            {
                MILAN_DEBUGW(ELOG_EngineHooks, L"shared shader guard: held %d shader(s) through %s", static_cast<int>(Held.size()), Cache->GetFullName().Chars());
            }
        }

        void FShader_Release_hook(void* Shader)
        {
            INT const RefCount = *reinterpret_cast<INT const*>(static_cast<BYTE const*>(Shader) + k_shaderRefCountOffset);
            if (g_loadDepth > 0 && RefCount == 1 && GetCurrentThreadId() == g_loadThread)
            {
                // This is the only copy of the shader, and we're in the middle of a shader cache load
                // Keep reference so a layer shader can still use it in this SC load
                g_heldShaders.push_back(Shader);
                // Do not release
                return;
            }
            FShader_Release_orig(Shader);
        }
    }

    void Initialize(::LESDK::Initializer& Context)
    {
        void* const LoadAddress = Context.Resolve(GLOBAL_USHADERCACHE_LOAD_PHOOK);
        void* const ReleaseAddress = Context.Resolve(GLOBAL_FSHADER_RELEASE_PHOOK);
        if (LoadAddress == nullptr || ReleaseAddress == nullptr)
        {
            MILAN_WARNW(ELOG_Startup, L"Shared shader guard: hook not installed");
            return;
        }

        INSTALL_HOOK_TWO_ADDR(FShader, Release, ReleaseAddress);
        if (FShader_Release_orig == nullptr)
        {
            MILAN_ERRORW(ELOG_Startup, L"Shared shader guard: failed to create the shader release hook");
            return;
        }
        INSTALL_HOOK_TWO_ADDR(UShaderCache, Load, LoadAddress);
        if (UShaderCache_Load_orig == nullptr)
        {
            MILAN_ERRORW(ELOG_Startup, L"Shared shader guard: failed to create the shader cache load hook");
            return;
        }
        MILAN_INFOW(ELOG_Startup, L"Shared shader guard: installed shader cache hooks");
    }

    void Uninstall(::LESDK::Initializer& Context)
    {
        if (UShaderCache_Load_orig != nullptr)
        {
            Context.UninstallHook("UShaderCache::Load");
        }
        if (FShader_Release_orig != nullptr)
        {
            for (void* const Shader : g_heldShaders)
            {
                FShader_Release_orig(Shader);
            }
            g_heldShaders.clear();
            Context.UninstallHook("FShader::Release");
        }
        UShaderCache_Load_orig = nullptr;
        FShader_Release_orig = nullptr;
    }
}
