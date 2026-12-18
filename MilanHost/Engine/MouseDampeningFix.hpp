/**
 * @file        MilanHost/Engine/MouseDampeningFix.hpp
 * @brief       Opt-in ([milan.input] fps_independent_mouse), which makes BioPlayerInput's mouse dampening match 60 FPS at any frame rate
 */

#pragma once

#include <array>

#include <LESDK/Headers.hpp>
#include "Engine/MouseDampeningPolicy.hpp"

class CCommands;

namespace MouseDampeningFix
{
    /**
     * Scales the dampening curve for one BioPlayerInput.PreProcessInput call and restores it when destroyed
     */
    class FCurveScope final
    {
        FInterpCurveFloat* Curve{ nullptr };
        int Count{ 0 };
        std::array<float, Policy::k_maxPoints * 2> Saved{};

    public:
        FCurveScope(UObject* Context, FFrame* Stack);
        ~FCurveScope();

        FCurveScope(FCurveScope const&) = delete;
        FCurveScope& operator=(FCurveScope const&) = delete;
    };

    void RegisterCommands(CCommands& Commands);
}
