/**
 * @file        MilanHost/Engine/SharedShaderGuard.hpp
 * @brief       Keeps shaders shared between material shader maps alive until their shader cache finishes loading as they can be shared between maps
 */

#pragma once

#include <LESDK/Init.hpp>

namespace SharedShaderGuard
{
    void Initialize(::LESDK::Initializer& Context);
    void Uninstall(::LESDK::Initializer& Context);
}
