#include <algorithm>
#include <array>
#include <cstdint>
#include <iostream>
#include <stdexcept>
#include <string_view>

#include "Online/NatTraversal.hpp"
#include "Online/Rendezvous.hpp"

using namespace std::chrono_literals;
using NatTraversal::EFallback;

namespace
{
    void Check(bool const Value, char const* const Message)
    {
        if (!Value)
        {
            throw std::runtime_error(Message);
        }
    }

    constexpr NatTraversal::Address k_target{ 0x0A0B0C0Du, 50000 };
    constexpr NatTraversal::Address k_mapped{ 0x0A0B0C0Du, 3074 };

    // Returns the fallback input of a joiner whose host has a UPnP port and a bound relay, but hasn't answered on any of them
    constexpr NatTraversal::FallbackInput Silent(std::chrono::milliseconds const SinceTravel, EFallback const Current = EFallback::None)
    {
        NatTraversal::FallbackInput Input{};
        Input.TargetKind = "PublicObserved";
        Input.Target = k_target;
        Input.Mapped = k_mapped;
        Input.RelayBound = true;
        Input.SinceTravel = SinceTravel;
        Input.Current = Current;
        return Input;
    }

    // Fixed vectors shared with MilanServer's relay tests: session 00..0f, secret 20..3f, sequence 0x0123456789abcdef
    constexpr std::string_view k_sessionIdText = "AAECAwQFBgcICQoLDA0ODw";
    constexpr std::string_view k_secretText = "ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8";
    constexpr std::uint64_t k_sequence = 0x0123456789ABCDEFull;
    constexpr std::array<std::uint8_t, 16> k_hostBindTag{ 0xaf, 0x42, 0x69, 0x84, 0xdf, 0xfc, 0x22, 0x2a, 0x38, 0x59, 0xcf, 0x6e, 0xbc, 0xee, 0x24, 0xff };
    constexpr std::array<std::uint8_t, 16> k_joinerBindTag{ 0x41, 0x31, 0xd4, 0x22, 0x55, 0x1a, 0x0e, 0x1b, 0x88, 0x28, 0x58, 0xf0, 0xa3, 0x92, 0x61, 0x96 };
    // RelayBound for the joiner side, observed endpoint 203.0.113.7:50000
    constexpr std::array<std::uint8_t, 16> k_joinerBoundTag{ 0xd5, 0xf3, 0xda, 0x9e, 0x93, 0x0c, 0xe6, 0xfe, 0xa4, 0x80, 0xef, 0xcf, 0x70, 0x68, 0x6f, 0x3b };

    void CheckBind(Rendezvous::ERelaySide const Side, std::array<std::uint8_t, 16> const& Tag, Rendezvous::Id16 const& Session, Rendezvous::Key const& Secret)
    {
        std::array<std::uint8_t, Rendezvous::k_relayBindLength> Bind{};
        Rendezvous::WriteRelayBind(Bind, Side, Session, k_sequence, Secret);
        std::array<std::uint8_t, 8> const Header{ 'M', 'L', 'N', 'R', 1, 3, static_cast<std::uint8_t>(Side), 0 };
        std::array<std::uint8_t, 8> const Sequence{ 0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF };
        for (std::size_t i = 0; i < 64; ++i)
        {
            std::uint8_t Expected = 0;
            if (i < 8) { Expected = Header[i]; }
            else if (i < 24) { Expected = Session[i - 8]; }
            else if (i < 32) { Expected = Sequence[i - 24]; }
            else if (i >= 48) { Expected = Tag[i - 48]; }
            Check(Bind[i] == Expected, "RelayBind bytes differ from the fixed vector");
        }
        Check(Rendezvous::Classify(Bind.data(), Bind.size()) == Rendezvous::EPacket::None, "a RelayBind classified as an incoming packet");
    }
}

// The fallback order is constexpr, so the main steps are also checked at compile time.
static_assert(NatTraversal::NextFallback(Silent(1s)) == EFallback::None);
static_assert(NatTraversal::NextFallback(Silent(3s)) == EFallback::Mapped);
static_assert(NatTraversal::NextFallback(Silent(6s, EFallback::Mapped)) == EFallback::Relay);

int main()
try
{
    // Target -> UPnP port -> relay, by time alone
    Check(NatTraversal::NextFallback(Silent(0ms)) == EFallback::None, "fell back at travel");
    Check(NatTraversal::NextFallback(Silent(2999ms)) == EFallback::None, "fell back before the UPnP delay");
    Check(NatTraversal::NextFallback(Silent(3000ms)) == EFallback::Mapped, "UPnP port not used after 3 s");
    Check(NatTraversal::NextFallback(Silent(5999ms, EFallback::Mapped)) == EFallback::Mapped, "relay used before 6 s");
    Check(NatTraversal::NextFallback(Silent(6000ms, EFallback::Mapped)) == EFallback::Relay, "relay not used after 6 s");

    // Without a UPnP port the target is kept until the relay is due
    NatTraversal::FallbackInput NoMapped = Silent(3000ms);
    NoMapped.Mapped = {};
    Check(NatTraversal::NextFallback(NoMapped) == EFallback::None, "fell back without a UPnP port");
    NoMapped.SinceTravel = 6000ms;
    Check(NatTraversal::NextFallback(NoMapped) == EFallback::Relay, "relay not used without a UPnP port");

    // The relay comes early once only it answers probes, but not before the UPnP delay
    NatTraversal::FallbackInput Early = Silent(1000ms);
    Early.RelayAnswered = true;
    Check(NatTraversal::NextFallback(Early) == EFallback::None, "relay used before the UPnP delay");
    Early.SinceTravel = 3000ms;
    Check(NatTraversal::NextFallback(Early) == EFallback::Relay, "verified relay not preferred to a silent UPnP port");
    Early.DirectAnswered = true;
    Check(NatTraversal::NextFallback(Early) == EFallback::Mapped, "verified relay preferred to a verified direct path");

    // An answering UPnP port is used at once and keeps the relay away
    NatTraversal::FallbackInput MappedAnswers = Silent(500ms);
    MappedAnswers.MappedAnswered = true;
    MappedAnswers.DirectAnswered = true;
    Check(NatTraversal::NextFallback(MappedAnswers) == EFallback::Mapped, "answering UPnP port not used early");
    MappedAnswers.SinceTravel = 10s;
    MappedAnswers.Current = EFallback::Mapped;
    Check(NatTraversal::NextFallback(MappedAnswers) == EFallback::Mapped, "answering UPnP port given up for the relay");

    // An answering target, an unbound relay, a relay target or a relay in use stop the steps
    NatTraversal::FallbackInput Answered = Silent(10s);
    Answered.TargetAnswered = true;
    Check(NatTraversal::NextFallback(Answered) == EFallback::None, "answering target given up");
    NatTraversal::FallbackInput Unbound = Silent(10s, EFallback::Mapped);
    Unbound.RelayBound = false;
    Check(NatTraversal::NextFallback(Unbound) == EFallback::Mapped, "unbound relay used");
    NatTraversal::FallbackInput RelayTarget = Silent(10s);
    RelayTarget.TargetKind = "Relay";
    Check(NatTraversal::NextFallback(RelayTarget) == EFallback::None, "relay target redirected");
    NatTraversal::FallbackInput InUse = Silent(10s, EFallback::Relay);
    InUse.DirectAnswered = true;
    Check(NatTraversal::NextFallback(InUse) == EFallback::Relay, "relay stepped back");

    // The UPnP step keeps its old rules: public targets only, same address, another port
    NatTraversal::FallbackInput Lan = Silent(3000ms);
    Lan.TargetKind = "Lan";
    Lan.RelayBound = false;
    Check(NatTraversal::NextFallback(Lan) == EFallback::None, "LAN target given up for the UPnP port");
    NatTraversal::FallbackInput Reported = Silent(3000ms);
    Reported.TargetKind = "PublicReported";
    Check(NatTraversal::NextFallback(Reported) == EFallback::Mapped, "reported target not given up");
    NatTraversal::FallbackInput OtherAddress = Silent(3000ms);
    OtherAddress.Mapped = { 0x01020304u, 3074 };
    Check(NatTraversal::NextFallback(OtherAddress) == EFallback::None, "UPnP port on another address used");
    NatTraversal::FallbackInput SamePort = Silent(3000ms);
    SamePort.Mapped = k_target;
    Check(NatTraversal::NextFallback(SamePort) == EFallback::None, "UPnP port equal to the target used");

    // Wire format against the fixed vectors
    Rendezvous::Id16 Session{};
    Rendezvous::Key Secret{};
    Check(Rendezvous::DecodeBase64Url(k_sessionIdText, Session), "session ID did not decode");
    Check(Rendezvous::DecodeBase64Url(k_secretText, Secret), "secret did not decode");
    for (std::size_t i = 0; i < Session.size(); ++i)
    {
        Check(Session[i] == i, "session ID decoded wrong");
    }
    for (std::size_t i = 0; i < Secret.size(); ++i)
    {
        Check(Secret[i] == 0x20 + i, "secret decoded wrong");
    }
    CheckBind(Rendezvous::ERelaySide::Host, k_hostBindTag, Session, Secret);
    CheckBind(Rendezvous::ERelaySide::Joiner, k_joinerBindTag, Session, Secret);

    std::array<std::uint8_t, Rendezvous::k_relayBoundLength> Bound{ 'M', 'L', 'N', 'R', 1, 4, 1, 0 };
    std::copy(Session.begin(), Session.end(), Bound.begin() + 8);
    std::array<std::uint8_t, 14> const Tail{ 0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF, 203, 0, 113, 7, 0xC3, 0x50 };
    std::copy(Tail.begin(), Tail.end(), Bound.begin() + 24);
    std::copy(k_joinerBoundTag.begin(), k_joinerBoundTag.end(), Bound.begin() + 40);
    Check(Rendezvous::Classify(Bound.data(), Bound.size()) == Rendezvous::EPacket::RelayBound, "RelayBound not classified");

    std::uint64_t Sequence = 0;
    std::uint32_t Address = 0;
    std::uint16_t Port = 0;
    Check(Rendezvous::ReadRelayBound(Bound, Rendezvous::ERelaySide::Joiner, Session, Secret, Sequence, Address, Port), "fixed RelayBound rejected");
    auto const* const Ip = reinterpret_cast<std::uint8_t const*>(&Address);
    Check(Sequence == k_sequence && Port == 50000 && Ip[0] == 203 && Ip[1] == 0 && Ip[2] == 113 && Ip[3] == 7, "RelayBound fields read wrong");
    Check(!Rendezvous::ReadRelayBound(Bound, Rendezvous::ERelaySide::Host, Session, Secret, Sequence, Address, Port), "RelayBound for the other side accepted");
    Rendezvous::Id16 OtherSession = Session;
    OtherSession[0] ^= 1;
    Check(!Rendezvous::ReadRelayBound(Bound, Rendezvous::ERelaySide::Joiner, OtherSession, Secret, Sequence, Address, Port), "RelayBound for another session accepted");
    auto Tampered = Bound;
    Tampered[37] ^= 1;
    Check(!Rendezvous::ReadRelayBound(Tampered, Rendezvous::ERelaySide::Joiner, Session, Secret, Sequence, Address, Port), "tampered RelayBound accepted");
    Check(Rendezvous::Classify(Bound.data(), Bound.size() - 1) == Rendezvous::EPacket::None, "short RelayBound classified");

    std::cout << "Relay policy tests passed (fallback order, RelayBind and RelayBound fixed vectors).\n";
    return 0;
}
catch (std::exception const& Error)
{
    std::cerr << "Relay policy test failed: " << Error.what() << '\n';
    return 1;
}
