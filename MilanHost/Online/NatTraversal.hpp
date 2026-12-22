/**
 * @file        MilanHost/Online/NatTraversal.hpp
 * @header      Decisions about NAT behaviour, kept free of engine types so they can be tested.
 */

#pragma once

#include <chrono>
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

    /** Where a joiner sends the game's traffic for its travel target when the target stays silent */
    enum class EFallback
    {
        None,       // The travel target itself
        Mapped,     // The host's UPnP-mapped port
        Relay,      // The matchmaker's relay port for this joiner
    };

    constexpr std::chrono::milliseconds k_mappedFallbackDelay{ 3000 };
    constexpr std::chrono::milliseconds k_relayFallbackDelay{ 6000 };

    struct FallbackInput
    {
        std::string_view            TargetKind{};
        Address                     Target{};
        Address                     Mapped{};                   // Host's UPnP-mapped candidate, port 0 for none
        bool                        RelayBound{ false };        // The relay confirmed this joiner's bind
        bool                        TargetAnswered{ false };    // Game traffic arrived, or a probe ack came from Target
        bool                        MappedAnswered{ false };    // A probe ack came from Mapped
        bool                        DirectAnswered{ false };    // A probe ack came from any of the host's own candidates
        bool                        RelayAnswered{ false };     // A probe ack came back through the relay
        std::chrono::milliseconds   SinceTravel{ 0 };
        EFallback                   Current{ EFallback::None };
    };

    /** Returns where a joiner should send its game traffic now: the target, the host's UPnP port, or the relay */
    constexpr EFallback NextFallback(FallbackInput const& In)
    {
        if (In.TargetKind == "Relay" || In.TargetAnswered || In.Current == EFallback::Relay)
        {
            return In.Current;
        }

        bool const Direct = In.DirectAnswered || In.MappedAnswered;
        bool const RelayDue = In.RelayBound && !Direct
            && (In.SinceTravel >= k_relayFallbackDelay || (In.RelayAnswered && In.SinceTravel >= k_mappedFallbackDelay));
        if (RelayDue)
        {
            return EFallback::Relay;
        }
        if (In.Current == EFallback::Mapped)
        {
            return EFallback::Mapped;
        }

        bool const MappedApplies = (In.TargetKind == "PublicObserved" || In.TargetKind == "PublicReported") && In.Mapped.Ip == In.Target.Ip && In.Mapped.Port != 0 && In.Mapped.Port != In.Target.Port;
        if (MappedApplies && (In.MappedAnswered || In.SinceTravel >= k_mappedFallbackDelay))
        {
            return EFallback::Mapped;
        }
        return In.Current;
    }
}
