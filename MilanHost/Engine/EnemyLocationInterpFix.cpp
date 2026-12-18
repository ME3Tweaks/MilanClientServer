#include <atomic>
#include <cwchar>

#include <LESDK/Headers.hpp>
#include "Base/Logger.hpp"
#include "Components/CCommands.hpp"
#include "Engine/EnemyLocationInterpFix.hpp"
#include "Engine/EnemyLocationInterpPolicy.hpp"
#include "Engine/Hooks.hpp"


// ! Hook patterns.
// ========================================

// ABioAiController::InterpEnemyLocation(int Index)
#define GLOBAL_ABIOAICONTROLLER_INTERPENEMYLOCATION_RVA     ::LESDK::Address::FromOffset(0xB0F670)


namespace EnemyLocationInterpFix
{
    namespace
    {
        using t_ABioAiController_InterpEnemyLocation = void(ABioAiController*, int);
        t_ABioAiController_InterpEnemyLocation* ABioAiController_InterpEnemyLocation_orig = nullptr;

        std::atomic<bool> g_enabled{ true };

        float RampSpeed(ABioAiController const* const Controller, APawn const* const Pawn)
        {
            auto const* const BioPawn = Pawn->Cast<ABioPawn>();
            bool const Storming = BioPawn != nullptr && BioPawn->bStorming;
            FVector const& Velocity = Pawn->Velocity;
            float const SpeedSq = Velocity.X * Velocity.X + Velocity.Y * Velocity.Y + Velocity.Z * Velocity.Z;
            return Controller->InterpEnemyLocSpeed * Policy::SpeedScale(Storming, SpeedSq);
        }

        // Shifts InitialSeenTime for the native call so its blend matches 60 FPS
        // Once the call is done it restores the value so other uses aren't messed with
        void ABioAiController_InterpEnemyLocation_hook(ABioAiController* const Controller, int const Index)
        {
            if (!g_enabled.load(std::memory_order_relaxed) || Controller == nullptr || Controller->WorldInfo == nullptr || Index < 0 || Index >= static_cast<int>(Controller->EnemyList.Count()))
            {
                // Not enabled or OOB of enemy list, change nothing
                ABioAiController_InterpEnemyLocation_orig(Controller, Index);
                return;
            }


            FEnemyInfo& Enemy = Controller->EnemyList.GetData()[Index];
            float const Now = Controller->WorldInfo->GameTimeSeconds;
            if (Enemy.Pawn == nullptr || Enemy.InterpTime == Now)
            {
                // Change nothing
                ABioAiController_InterpEnemyLocation_orig(Controller, Index);
                return;
            }

            // Adjust the seen time
            Policy::FSeenTimeInput Input{};
            Input.Now = Now;
            Input.LastInterpTime = Enemy.InterpTime;
            Input.InitialSeenTime = Enemy.InitialSeenTime;
            Input.Speed = RampSpeed(Controller, Enemy.Pawn);
            auto const Adjusted = Policy::AdjustedInitialSeenTime(Input);
            if (!Adjusted)
            {
                // We didn't adjust anything
                ABioAiController_InterpEnemyLocation_orig(Controller, Index);
                return;
            }

            // Set the adjusted time, call the original function, then restore it
            float const Saved = Enemy.InitialSeenTime;
            Enemy.InitialSeenTime = *Adjusted;
            ABioAiController_InterpEnemyLocation_orig(Controller, Index);
            Controller->EnemyList.GetData()[Index].InitialSeenTime = Saved;
        }
    }

    void Initialize(::LESDK::Initializer& Context)
    {
        void* const Target = Context.Resolve(GLOBAL_ABIOAICONTROLLER_INTERPENEMYLOCATION_RVA);
        if (Target == nullptr)
        {
            MILAN_WARNW(ELOG_Startup, L"Enemy location interp fix: target not found, disabled");
            return;
        }

        INSTALL_HOOK_TWO_ADDR(ABioAiController, InterpEnemyLocation, Target);
        if (ABioAiController_InterpEnemyLocation_orig == nullptr)
        {
            MILAN_ERRORW(ELOG_Startup, L"Enemy location interp fix: failed to create hook");
            return;
        }
        MILAN_INFOW(ELOG_Startup, L"Enemy location interp fix: installed");
    }

    void Uninstall(::LESDK::Initializer& Context)
    {
        if (ABioAiController_InterpEnemyLocation_orig != nullptr)
        {
            Context.UninstallHook("ABioAiController::InterpEnemyLocation");
        }
        ABioAiController_InterpEnemyLocation_orig = nullptr;
    }

    void RegisterCommands(CCommands& Commands)
    {
#ifndef _FINAL_RELEASE
        // aiinterp.fix on|off
        Commands.RegisterCommand(L"aiinterp", L"fix", [](wchar_t const* const Params)
            {
                if (std::wcsncmp(Params, L"on", 2) == 0)
                {
                    g_enabled.store(true);
                }
                else if (std::wcsncmp(Params, L"off", 3) == 0)
                {
                    g_enabled.store(false);
                }
                MILAN_INFOW(ELOG_EngineHooks, L"aiinterp.fix: %s%s", g_enabled.load() ? L"on" : L"off",  ABioAiController_InterpEnemyLocation_orig == nullptr ? L" (hook not installed)" : L"");
                return true;
            });
#else
        MILAN_UNUSED(Commands);
#endif
    }
}
