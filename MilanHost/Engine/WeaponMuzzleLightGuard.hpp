/**
 * @file        MilanHost/Engine/WeaponMuzzleLightGuard.hpp
 * @brief       Gives a weapon its own muzzle light when its class only inherited the parent's template. This fixes
 *              a crash in GC when a template is used instead of an instance, which is true for some stuff.
 */

#pragma once

#include <LESDK/Headers.hpp>
#include <LESDK/Init.hpp>

namespace WeaponMuzzleLightGuard
{
    void Initialize(::LESDK::Initializer& Context);

    void OnScriptCall(UObject* Context, FFrame* Stack);
}
