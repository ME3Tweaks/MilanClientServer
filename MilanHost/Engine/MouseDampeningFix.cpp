#include <atomic>
#include <cwchar>

#include <LESDK/Headers.hpp>
#include "Base/Logger.hpp"
#include "Components/CCommands.hpp"
#include "Engine/Intercept.hpp"
#include "Engine/MouseDampeningFix.hpp"
#include "Shell/ClientConfig.hpp"


namespace MouseDampeningFix
{
    namespace
    {
        // Console override for testing
        // Values: -1 uses the config
        // 0 forces off
        // 1 forces on
        std::atomic<int> g_override{ -1 };

        bool Enabled()
        {
            int const Override = g_override.load(std::memory_order_relaxed);
            if (Override >= 0)
            {
                return Override != 0;
            }
            return gp_clientConfig != nullptr && gp_clientConfig->FpsIndependentMouse;
        }
    }

    FCurveScope::FCurveScope(UObject* const Context, FFrame* const Stack)
    {
        static SFXName const k_preProcessInput{ L"PreProcessInput", 0 };
        static FunctionNamedIntercept s_preProcessInput{};
        if (Stack->Node->Name != k_preProcessInput || !Enabled() || !s_preProcessInput.Applies(Stack->Node, L"SFXGame", L"BioPlayerInput", L"PreProcessInput"))
        {
            // Not applicable
            return;
        }

        auto* const Input = Context->Cast<UBioPlayerInput>();
        if (Input == nullptr || !Input->bUseMouseDampening || Stack->Locals == nullptr)
        {
            // Sanity check or mouse dampening is off
            return;
        }

        // PreProcessInput(float DeltaTime): the parameter is the first local
        float const DeltaTime = *reinterpret_cast<float const*>(Stack->Locals);
        auto const Scale = Policy::CurveScale(DeltaTime);
        int const Points = static_cast<int>(Input->MouseDampeningCurve.Points.Count());
        if (!Scale || Points <= 0 || Points > Policy::k_maxPoints)
        {
            return;
        }

        Curve = &Input->MouseDampeningCurve;
        Count = Points;
        FInterpCurvePointFloat* const Data = Curve->Points.GetData();
        for (int Index = 0; Index < Count; ++Index)
        {
            Saved[Index * 2] = Data[Index].InVal;
            Saved[Index * 2 + 1] = Data[Index].OutVal;
            Data[Index].InVal *= *Scale;
            Data[Index].OutVal *= *Scale;
        }
    }

    FCurveScope::~FCurveScope()
    {
        if (Curve == nullptr)
        {
            return;
        }

        FInterpCurvePointFloat* const Data = Curve->Points.GetData();
        for (int Index = 0; Index < Count; ++Index)
        {
            Data[Index].InVal = Saved[Index * 2];
            Data[Index].OutVal = Saved[Index * 2 + 1];
        }
    }

    void RegisterCommands([[maybe_unused]] CCommands& Commands)
    {
#ifndef _FINAL_RELEASE
        // mousedamp.fix on|off|config
        Commands.RegisterCommand(L"mousedamp", L"fix", [](wchar_t const* const Params)
            {
                if (std::wcsncmp(Params, L"on", 2) == 0)
                {
                    g_override.store(1);
                }
                else if (std::wcsncmp(Params, L"off", 3) == 0)
                {
                    g_override.store(0);
                }
                else if (std::wcsncmp(Params, L"config", 6) == 0)
                {
                    g_override.store(-1);
                }
                MILAN_INFOW(ELOG_EngineHooks, L"mousedamp.fix: %s%s", Enabled() ? L"on" : L"off", g_override.load() < 0 ? L" (from config)" : L" (console override)");
                return true;
            });
#endif
    }
}
