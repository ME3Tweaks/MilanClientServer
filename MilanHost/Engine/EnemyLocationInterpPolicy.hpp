/**
 * @file        MilanHost/Engine/EnemyLocationInterpPolicy.hpp
 * @brief       Frame-rate independent blend for ABioAiController::InterpEnemyLocation, tuned to match 60 FPS
 */

#pragma once

#include <algorithm>
#include <cmath>
#include <optional>

namespace EnemyLocationInterpFix::Policy
{
    // 60fps
    inline constexpr float k_referenceRate = 60.0f;
    // Longer gaps (hitches, dormant controllers) count as this many seconds
    inline constexpr float k_maxDeltaSeconds = 0.1f;
    // Native blend once the ramp has run its full length
    inline constexpr float k_saturatedAlpha = 0.95f;
    inline constexpr float k_stationarySpeedSq = 100.0f;
    inline constexpr float k_stationaryScale = 0.25f;
    inline constexpr float k_stormingScale = 0.75f;

    // Matches the native's ramp length multiplier for the tracked pawn
    constexpr float SpeedScale(bool const Storming, float const VelocitySizeSquared)
    {
        if (Storming)
        {
            // Faster if target is running
            return k_stormingScale;
        }
        return VelocitySizeSquared < k_stationarySpeedSq ? k_stationaryScale : 1.0f;
    }

    // The native's per-call blend factor
    constexpr float NativeAlpha(float const Elapsed, float const Speed)
    {
        return Elapsed < Speed ? Elapsed / Speed : k_saturatedAlpha;
    }

    // Blend that covers DeltaSeconds the same way repeated 60 FPS steps would
    inline float CorrectedAlpha(float const Alpha, float const DeltaSeconds)
    {
        float const Steps = std::clamp(DeltaSeconds, 0.0f, k_maxDeltaSeconds) * k_referenceRate;
        return 1.0f - std::pow(1.0f - Alpha, Steps);
    }

    struct FSeenTimeInput
    {
        float Now = 0.0f;
        float LastInterpTime = 0.0f;
        float InitialSeenTime = 0.0f;
        float Speed = 0.0f;
    };

    // Forces native to compute the correct seen time
    inline std::optional<float> AdjustedInitialSeenTime(FSeenTimeInput const& Input)
    {
        float const Delta = Input.Now - Input.LastInterpTime;
        float const Elapsed = Input.Now - Input.InitialSeenTime;
        if (!(Delta > 0.0f) || !(Elapsed > 0.0f) || !(Input.Speed > 0.0f))
        {
            return std::nullopt;
        }

        float const Alpha = CorrectedAlpha(NativeAlpha(Elapsed, Input.Speed), Delta);
        return Input.Now - Alpha * Input.Speed;
    }
}
