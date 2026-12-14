/**
 * @file        MilanHost/Online/NatTraversal.hpp
 * @header      Decisions about NAT behaviour, kept free of engine types so they can be tested.
 */

#pragma once

#include <cstdint>
#include <optional>
#include <string_view>


namespace NatTraversal
{
    /** How the NAT in front of a socket picks its public port */
    enum class EMapping
    {
        Unknown,
        Independent,    // One public port for every destination
        Dependent,      // A new public port per destination (symmetric NAT) - matchmaker will see a different port than the other clients
    };

    struct Address
    {
        std::uint32_t               Ip{ 0 };        // Network byte order
        std::uint16_t               Port{ 0 };      // Host byte order
    };

    /** Returns the mapping type for the given addresses */
    constexpr EMapping Classify(std::optional<Address> const Primary, std::optional<Address> const Secondary)
    {
        if (!Primary || !Secondary) {
            return EMapping::Unknown;
        }
        return Primary->Ip == Secondary->Ip && Primary->Port == Secondary->Port ? EMapping::Independent : EMapping::Dependent;
    }

    /** Mapping to char name conversion (for transmission) */
    constexpr char const* WireName(EMapping const Mapping)
    {
        switch (Mapping)
        {
            case EMapping::Independent: return "Independent";
            case EMapping::Dependent:   return "Dependent";
            default:                    return nullptr;
        }
    }

    /**
     * Whether a joiner should send the game's traffic for Target to Learned instead. A host
     * behind symmetric NAT reaches the joiner from another public port than the one the matchmaker
     * will see
     */
    constexpr bool ShouldRedirect(std::string_view const TargetKind, Address const Target, Address const Learned)
    {
        // Matching IPs but different ports means we should use the learned port rather than the target one
        return (TargetKind == "PublicObserved" || TargetKind == "PublicReported") && Learned.Ip == Target.Ip && Learned.Port != 0 && Learned.Port != Target.Port;
    }
}
