/**
 * @file        MilanHost/Engine/LevelVisibilityResend.hpp
 * @brief       Client periodically re-sends its visible levels to the host, which in vanilla executable
 *              drops reports that arrive before it has finished loading the map. This can cause clients to
 *              get some wacky desyncs on things like ladders or kismet
 */

#pragma once

#include <LESDK/Headers.hpp>

namespace LevelVisibilityResend
{
    // Called from UGameEngine_Tick_hook
    void Tick();
    // Host applies client reports of visible levels
    bool OnProcessEvent(UObject* Context, UFunction* Function, void* Parms);
}
