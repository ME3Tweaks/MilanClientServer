#include <iostream>
#include <stdexcept>

#include "Online/NatTraversal.hpp"

using namespace NatTraversal;

namespace
{
    void Check(bool const Value, char const* const Message)
    {
        if (!Value)
            throw std::runtime_error(Message);
    }

    constexpr Address k_public{ 0x0A0B0C0Du, 50000 };
}

// The decisions are constexpr, so the main cases are also checked at compile time.
static_assert(Classify(k_public, k_public) == EMapping::Independent);
static_assert(Classify(k_public, Address{ k_public.Ip, 50001 }) == EMapping::Dependent);
static_assert(!ShouldRedirect("PublicMapped", k_public, Address{ k_public.Ip, 50001 }));
static_assert(NextFallback(FallbackInput{ "PublicObserved", k_public, Address{ k_public.Ip, 50001 } }) == EFallback::None);
static_assert(NextFallback(FallbackInput{ .TargetKind = "PublicObserved", .Target = k_public, .Mapped = Address{ k_public.Ip, 50001 }, .SinceTravel = k_mappedFallbackDelay }) == EFallback::Mapped);

int main()
try
{
    Check(Classify(std::nullopt, k_public) == EMapping::Unknown, "missing primary classified");
    Check(Classify(k_public, std::nullopt) == EMapping::Unknown, "missing secondary classified");
    Check(Classify(k_public, k_public) == EMapping::Independent, "same endpoint not independent");
    Check(Classify(k_public, Address{ k_public.Ip, 40000 }) == EMapping::Dependent, "other port not dependent");
    Check(Classify(k_public, Address{ 0x0A0B0C0Eu, k_public.Port }) == EMapping::Dependent, "other address not dependent");

    Check(std::string_view{ WireName(EMapping::Independent) } == "Independent", "independent wire name");
    Check(std::string_view{ WireName(EMapping::Dependent) } == "Dependent", "dependent wire name");
    Check(WireName(EMapping::Unknown) == nullptr, "unknown reported");

    Address const Learned{ k_public.Ip, 61234 };
    Check(ShouldRedirect("PublicObserved", k_public, Learned), "observed target not redirected");
    Check(ShouldRedirect("PublicReported", k_public, Learned), "reported target not redirected");
    Check(!ShouldRedirect("PublicMapped", k_public, Learned), "mapped target redirected");
    Check(!ShouldRedirect("Lan", k_public, Learned), "LAN target redirected");
    Check(!ShouldRedirect("PublicObserved", k_public, k_public), "same port redirected");
    Check(!ShouldRedirect("PublicObserved", k_public, Address{ k_public.Ip, 0 }), "port 0 redirected");
    Check(!ShouldRedirect("PublicObserved", k_public, Address{ 0x01020304u, 61234 }), "other address redirected");

    // The UPnP step of NextFallback, with no relay offered (RelayPolicyTests covers the relay step)
    auto const UsesMapped = [](FallbackInput const& Input) { return NextFallback(Input) == EFallback::Mapped; };
    FallbackInput Fallback{};
    Fallback.TargetKind = "PublicObserved";
    Fallback.Target = k_public;
    Fallback.Mapped = Address{ k_public.Ip, 3074 };
    Check(!UsesMapped(Fallback), "fell back before the delay or a mapped answer");
    Fallback.SinceTravel = k_mappedFallbackDelay;
    Check(UsesMapped(Fallback), "silent target not given up after the delay");
    Fallback.TargetAnswered = true;
    Check(!UsesMapped(Fallback), "answering target given up");
    Fallback.TargetAnswered = false;
    Fallback.SinceTravel = {};
    Fallback.MappedAnswered = true;
    Check(UsesMapped(Fallback), "answering mapped port not used early");
    Fallback.TargetKind = "PublicReported";
    Check(UsesMapped(Fallback), "reported target not given up");
    Fallback.TargetKind = "Lan";
    Check(!UsesMapped(Fallback), "LAN target given up");
    Fallback.TargetKind = "PublicObserved";
    Fallback.Mapped = Address{ 0x01020304u, 3074 };
    Check(!UsesMapped(Fallback), "mapped port on another address used");
    Fallback.Mapped = k_public;
    Check(!UsesMapped(Fallback), "mapped port equal to target used");
    Fallback.Mapped = Address{ k_public.Ip, 0 };
    Check(!UsesMapped(Fallback), "mapped port 0 used");
    Fallback.Mapped = Address{ k_public.Ip, 3074 };
    Fallback.SinceTravel = k_relayFallbackDelay * 2;
    Check(NextFallback(Fallback) == EFallback::Mapped, "relay used without a bound relay");

    std::cout << "NAT traversal policy tests passed (mapping classification, wire names, redirect and mapped fallback decisions).\n";
}
catch (std::exception const& Error)
{
    std::cerr << "NAT traversal policy test failed: " << Error.what() << '\n';
    return 1;
}
