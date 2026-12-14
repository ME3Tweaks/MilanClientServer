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

    std::cout << "NAT traversal policy tests passed (mapping classification, wire names, redirect decisions).\n";
}
catch (std::exception const& Error)
{
    std::cerr << "NAT traversal policy test failed: " << Error.what() << '\n';
    return 1;
}
