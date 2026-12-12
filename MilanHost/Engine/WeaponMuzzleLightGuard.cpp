#include <unordered_set>

#include <LESDK/Headers.hpp>
#include "Base/Logger.hpp"
#include "Engine/Hooks.hpp"
#include "Engine/Intercept.hpp"
#include "Engine/WeaponMuzzleLightGuard.hpp"


// ! Hook patterns.
// ========================================

// UObject::StaticConstructObject (Class, Outer, Name, SetFlags, Template, Error, SubobjectRoot, InstanceGraph)
#define GLOBAL_UOBJECT_STATICCONSTRUCTOBJECT_RVA    ::LESDK::Address::FromOffset(0x131E60)

// GError - used by native callers 'Error' parameter
#define GLOBAL_GERROR_RVA                           ::LESDK::Address::FromOffset(0x17CD570)


// TEMPORARY - Can remove in post 1.1 builds
namespace WeaponMuzzleLightGuard
{
    namespace
    {
        using t_UObject_StaticConstructObject = UObject*(UClass* Class, UObject* Outer, SFXName Name, unsigned long long SetFlags, UObject* Template, void* Error, UObject* SubobjectRoot, void* InstanceGraph);
        t_UObject_StaticConstructObject* UObject_StaticConstructObject = nullptr;

        void** gp_error = nullptr;

        // Flags
        static constexpr unsigned long long RF_ClassDefaultObject = 0x200;
        static constexpr unsigned long long RF_ArchetypeObject = 0x400;

        // Reduces spam
        std::unordered_set<UClass*> g_loggedClasses{};

        // Is the given object (or one of its outers) a class default or archetype?
        bool IsTemplate(UObject const* Object)
        {
            for (UObject const* Current = Object; Current != nullptr; Current = Current->Outer)
            {
                if ((Current->ObjectFlags & (RF_ClassDefaultObject | RF_ArchetypeObject)) != 0)
                {
                    return true;
                }
            }
            return false;
        }

        // Generates a light instance for the given weapon
        void InstanceLight(ASFXWeapon* const Weapon)
        {
            UPointLightComponent* const Template = Weapon->LC_MuzzleFlashLight;
            if (Template == nullptr || !IsTemplate(Template) || IsTemplate(Weapon))
            {
                // Is a template weapon or not a template light on it
                return;
            }

            // Generate a light from the template so engine doesn't free it later and sudoku
            static SFXName const NameNone{ L"None", 0 };
            auto* const Light = static_cast<UPointLightComponent*>(UObject_StaticConstructObject(Template->Class, Weapon, NameNone, 0, Template, *gp_error, nullptr, nullptr));
            if (Light == nullptr)
            {
                MILAN_WARNW(ELOG_EngineHooks, L"Weapon muzzle light: could not copy %s", *Template->StaticFullName());
                return;
            }

            // Copied from the template
            Light->Scene = nullptr;
            Light->Owner = nullptr;
            Light->bAttached = 0; // Must be detached
            Weapon->LC_MuzzleFlashLight = Light;

            if (g_loggedClasses.insert(Weapon->Class).second)
            {
                MILAN_INFOW(ELOG_EngineHooks, L"Weapon muzzle light: %s shared %s -> generated instanced copy", *Weapon->Class->StaticFullName(), *Template->StaticFullName());
            }
        }
    }

    void Initialize(::LESDK::Initializer& Context)
    {
        UObject_StaticConstructObject = Context.ResolveTyped<t_UObject_StaticConstructObject>(GLOBAL_UOBJECT_STATICCONSTRUCTOBJECT_RVA);
        gp_error = Context.ResolveTyped<void*>(GLOBAL_GERROR_RVA);
        if (UObject_StaticConstructObject == nullptr || gp_error == nullptr)
        {
            UObject_StaticConstructObject = nullptr;
            MILAN_WARNW(ELOG_Startup, L"Weapon muzzle light guard: StaticConstructObject or GError not found, disabled");
            return;
        }
        MILAN_INFOW(ELOG_Startup, L"Weapon muzzle light guard: enabled");
    }

    void OnScriptCall(UObject* const Context, FFrame* const Stack)
    {
        if (UObject_StaticConstructObject == nullptr)
        {
            return;
        }

        // Override function that gets called through Super()
        static SFXName const k_attachMuzzleEffectsComponents{ L"AttachMuzzleEffectsComponents", 0 };
        static FunctionNamedIntercept s_attachMuzzleEffectsComponents{};
        if (Stack->Node->Name != k_attachMuzzleEffectsComponents || !s_attachMuzzleEffectsComponents.Applies(Stack->Node, L"SFXGame", L"SFXWeapon", L"AttachMuzzleEffectsComponents"))
        {
            return;
        }

        if (auto* const Weapon = Context->Cast<ASFXWeapon>())
        {
            InstanceLight(Weapon);
        }
    }
}
