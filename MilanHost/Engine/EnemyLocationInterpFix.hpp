/**
 * @file        MilanHost/Engine/EnemyLocationInterpFix.hpp
 * @brief       Makes the AI's interpolated enemy location (what enemies aim at) converge at the same rate at any frame rate (targeting 60fps)
 */

#pragma once

#include <LESDK/Init.hpp>

class CCommands;

namespace EnemyLocationInterpFix
{
    void Initialize(::LESDK::Initializer& Context);
    void Uninstall(::LESDK::Initializer& Context);
    void RegisterCommands(CCommands& Commands);
}
