/**
 * @file        MilanHost/Engine/MouseDampeningPolicy.hpp
 * @brief       Frame-rate independent scale for BioPlayerInput's MouseDampeningCurve, tuned to match 60 FPS
 */

#pragma once

#include <algorithm>
#include <optional>

namespace MouseDampeningFix::Policy
{
    // 60fps
    inline constexpr float k_referenceRate = 60.0f;
    // Clamp frame times to these, in seconds
    inline constexpr float k_minDeltaSeconds = 0.001f;
    inline constexpr float k_maxDeltaSeconds = 0.1f;
    // Curves with more points than this are left alone
    inline constexpr int k_maxPoints = 16;

    inline std::optional<float> CurveScale(float const DeltaSeconds)
    {
        if (!(DeltaSeconds > 0.0f))
        {
            return std::nullopt;
        }
        return std::clamp(DeltaSeconds, k_minDeltaSeconds, k_maxDeltaSeconds) * k_referenceRate;
    }
}
