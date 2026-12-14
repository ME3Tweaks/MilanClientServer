// Compiled with SKIP_PRECOMPILE_HEADERS; see PortMapping.hpp.

#define WIN32_LEAN_AND_MEAN
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <optional>
#include <random>
#include <string>
#include <system_error>
#include <thread>
#include <utility>

#include <miniupnpc.h>
#include <upnpcommands.h>
#include <upnperrors.h>

#include "Online/PortMapping.hpp"


namespace
{
    using Clock = std::chrono::steady_clock;

    constexpr int k_discoverMs = 2000;
    constexpr int k_leaseSeconds = 3600;
    constexpr auto k_routerCacheLifetime = std::chrono::minutes(10);
    constexpr char const* k_description = "Legendary Edition Multiplayer";
    constexpr int k_conflictRetries = 3;
    // UPnP error codes (UPnP IGD WANIPConnection).
    constexpr int k_conflictInMappingEntry = 718;
    constexpr int k_onlyPermanentLeasesSupported = 725;

    struct Shared
    {
        std::mutex                  Mutex{};
        std::condition_variable     Wake{};
        std::uint16_t               Desired{ 0 };
        bool                        Started{ false };
        bool                        Stop{ false };
        bool                        Stopped{ false };
        PortMapping::Status         Published{};
    };

    // Never freed: the detached worker may still run while the process exits.
    Shared& SharedState()
    {
        static Shared* const s_shared = new Shared{};
        return *s_shared;
    }

    void Publish(PortMapping::EState const State, std::uint16_t const LocalPort, std::string Detail = {},
        std::uint16_t const ExternalPort = 0, std::uint32_t const ExternalAddress = 0)
    {
        Shared& S = SharedState();
        std::lock_guard Lock{ S.Mutex };
        PortMapping::Status Next{};
        Next.State = State;
        Next.LocalPort = LocalPort;
        Next.ExternalPort = ExternalPort;
        Next.ExternalAddress = ExternalAddress;
        Next.Detail = std::move(Detail);
        Next.Revision = S.Published.Revision + 1;
        S.Published = std::move(Next);
    }

    std::string DescribeError(int const Code)
    {
        char const* const Text = strupnperror(Code);
        return "error " + std::to_string(Code) + (Text != nullptr ? std::string{ " (" } + Text + ")" : std::string{});
    }

    std::uint32_t ParseIPv4(char const* const Text)
    {
        IN_ADDR Address{};
        return Text != nullptr && Text[0] != '\0' && ::inet_pton(AF_INET, Text, &Address) == 1 ? Address.s_addr : 0;
    }

    struct Router
    {
        bool                        Valid{ false };
        Clock::time_point           FoundAt{};
        UPNPUrls                    Urls{};
        IGDdatas                    Data{};
        char                        LanAddress[64]{};

        Router() = default;
        Router(Router const&) = delete;
        Router& operator=(Router const&) = delete;
        ~Router() { Forget(); }

        void Forget()
        {
            if (Valid)
                FreeUPNPUrls(&Urls);
            Valid = false;
            Urls = {};
            Data = {};
            LanAddress[0] = '\0';
        }

        char const* Control() const { return Urls.controlURL; }
        char const* Service() const { return Data.first.servicetype; }
    };

    bool Discover(Router& R, std::string& OutWhy)
    {
        R.Forget();
        int Error = 0;
        UPNPDev* const Devices = upnpDiscover(k_discoverMs, nullptr, nullptr, UPNP_LOCAL_PORT_ANY, 0, 2, &Error);
        if (Devices == nullptr)
        {
            OutWhy = "no UPnP router answered";
            return false;
        }

        char Wan[64]{};
        int const Result = UPNP_GetValidIGD(Devices, &R.Urls, &R.Data, R.LanAddress, sizeof(R.LanAddress), Wan, sizeof(Wan));
        freeUPNPDevlist(Devices);
        if (Result == UPNP_NO_IGD)
        {
            OutWhy = "no UPnP internet gateway found";
            return false;
        }

        // Any other result allocated the URLs.
        R.Valid = true;
        if (Result != UPNP_CONNECTED_IGD)
        {
            OutWhy = Result == UPNP_PRIVATEIP_IGD ? "the router's internet address is private (double NAT or carrier-grade NAT)"
                : Result == UPNP_DISCONNECTED_IGD ? "the UPnP router reports it is not connected"
                : "the UPnP device found is not an internet gateway";
            R.Forget();
            return false;
        }
        R.FoundAt = Clock::now();
        return true;
    }

    int AddMapping(Router const& R, std::uint16_t const ExternalPort, std::uint16_t const LocalPort, char const* const Lease)
    {
        char External[8]{};
        char Internal[8]{};
        std::snprintf(External, sizeof(External), "%u", static_cast<unsigned>(ExternalPort));
        std::snprintf(Internal, sizeof(Internal), "%u", static_cast<unsigned>(LocalPort));
        return UPNP_AddPortMapping(R.Control(), R.Service(), External, Internal, R.LanAddress, k_description, "UDP", nullptr, Lease);
    }

    struct Held
    {
        std::uint16_t               LocalPort{ 0 };
        std::uint16_t               ExternalPort{ 0 };
        bool                        Permanent{ false };
        Clock::time_point           RenewAt{};
    };

    // Maps LocalPort to the same external port, or to another one when that port is taken.
    std::optional<Held> Map(Router const& R, std::uint16_t const LocalPort, int& OutResult)
    {
        Held Mapping{};
        Mapping.LocalPort = LocalPort;
        Mapping.ExternalPort = LocalPort;
        std::string const LeaseText = std::to_string(k_leaseSeconds);
        char const* Lease = LeaseText.c_str();

        int Result = AddMapping(R, LocalPort, LocalPort, Lease);
        if (Result == k_onlyPermanentLeasesSupported)
        {
            Lease = "0";
            Mapping.Permanent = true;
            Result = AddMapping(R, LocalPort, LocalPort, Lease);
        }

        if (Result == k_conflictInMappingEntry && std::strstr(R.Service(), ":2") != nullptr)
        {
            // IGD v2 picks a free port itself.
            char Port[8]{};
            std::snprintf(Port, sizeof(Port), "%u", static_cast<unsigned>(LocalPort));
            char Reserved[6]{};
            Result = UPNP_AddAnyPortMapping(R.Control(), R.Service(), Port, Port, R.LanAddress, k_description, "UDP", nullptr, Lease, Reserved);
            int const Picked = std::atoi(Reserved);
            if (Result == UPNPCOMMAND_SUCCESS && Picked > 0 && Picked <= 65535)
                Mapping.ExternalPort = static_cast<std::uint16_t>(Picked);
            else
                Result = k_conflictInMappingEntry;
        }

        std::mt19937 Random{ std::random_device{}() };
        std::uniform_int_distribution<int> Dynamic{ 49152, 65535 };
        for (int Attempt = 0; Result == k_conflictInMappingEntry && Attempt < k_conflictRetries; ++Attempt)
        {
            Mapping.ExternalPort = static_cast<std::uint16_t>(Dynamic(Random));
            Result = AddMapping(R, Mapping.ExternalPort, LocalPort, Lease);
        }

        OutResult = Result;
        if (Result != UPNPCOMMAND_SUCCESS)
            return std::nullopt;
        Mapping.RenewAt = Clock::now() + std::chrono::seconds(k_leaseSeconds / 2);
        return Mapping;
    }

    void Unmap(Router const& R, Held const& Mapping)
    {
        if (!R.Valid)
            return;
        char External[8]{};
        std::snprintf(External, sizeof(External), "%u", static_cast<unsigned>(Mapping.ExternalPort));
        UPNP_DeletePortMapping(R.Control(), R.Service(), External, "UDP", nullptr);
    }

    std::uint32_t ExternalAddress(Router const& R)
    {
        char Address[64]{};
        return UPNP_GetExternalIPAddress(R.Control(), R.Service(), Address) == UPNPCOMMAND_SUCCESS ? ParseIPv4(Address) : 0;
    }

    // Adds the mapping, finding the router first. A router remembered from earlier that no
    // longer answers is looked for again once.
    void Apply(Router& R, std::optional<Held>& Mapping, std::uint16_t const LocalPort)
    {
        Publish(PortMapping::EState::Working, LocalPort);
        bool const Cached = R.Valid && Clock::now() - R.FoundAt < k_routerCacheLifetime;
        std::string Why{};
        if (!Cached && !Discover(R, Why))
        {
            Publish(PortMapping::EState::Unavailable, LocalPort, std::move(Why));
            return;
        }

        int Result = 0;
        Mapping = Map(R, LocalPort, Result);
        if (!Mapping && Cached && Result == UPNPCOMMAND_HTTP_ERROR)
        {
            if (!Discover(R, Why))
            {
                Publish(PortMapping::EState::Unavailable, LocalPort, std::move(Why));
                return;
            }
            Mapping = Map(R, LocalPort, Result);
        }
        if (!Mapping)
        {
            Publish(PortMapping::EState::Unavailable, LocalPort, "the router refused the mapping: " + DescribeError(Result));
            return;
        }
        Publish(PortMapping::EState::Mapped, LocalPort, Mapping->Permanent ? "permanent lease" : std::string{},
            Mapping->ExternalPort, ExternalAddress(R));
    }

    void WorkerLoop()
    {
        WSADATA WinsockData{};
        bool const Winsock = ::WSAStartup(MAKEWORD(2, 2), &WinsockData) == 0;

        Shared& S = SharedState();
        Router R{};
        std::optional<Held> Mapping{};
        std::uint16_t Applied = 0;
        for (;;)
        {
            std::uint16_t Desired = 0;
            bool Stop = false;
            {
                std::unique_lock Lock{ S.Mutex };
                auto const Ready = [&] { return S.Stop || S.Desired != Applied; };
                if (Mapping && !Mapping->Permanent)
                    S.Wake.wait_until(Lock, Mapping->RenewAt, Ready);
                else
                    S.Wake.wait(Lock, Ready);
                Desired = S.Desired;
                Stop = S.Stop;
            }

            if (Mapping && (Stop || Mapping->LocalPort != Desired))
            {
                Unmap(R, *Mapping);
                Mapping.reset();
            }
            if (Stop)
                break;

            if (Desired != Applied)
            {
                Applied = Desired;
                if (Desired == 0)
                    Publish(PortMapping::EState::Idle, 0);
                else
                    Apply(R, Mapping, Desired);
            }
            else if (Mapping && !Mapping->Permanent && Clock::now() >= Mapping->RenewAt)
            {
                std::string const Lease = std::to_string(k_leaseSeconds);
                int const Result = AddMapping(R, Mapping->ExternalPort, Mapping->LocalPort, Lease.c_str());
                if (Result == UPNPCOMMAND_SUCCESS)
                {
                    Mapping->RenewAt = Clock::now() + std::chrono::seconds(k_leaseSeconds / 2);
                }
                else
                {
                    Publish(PortMapping::EState::Unavailable, Mapping->LocalPort, "renewing the mapping failed: " + DescribeError(Result));
                    Mapping.reset();
                }
            }
        }

        R.Forget();
        if (Winsock)
            ::WSACleanup();
        std::lock_guard Lock{ S.Mutex };
        S.Stopped = true;
        S.Wake.notify_all();
    }
}


namespace PortMapping
{
    void Request(std::uint16_t const LocalPort)
    {
        Shared& S = SharedState();
        {
            std::lock_guard Lock{ S.Mutex };
            if (S.Stop || S.Desired == LocalPort)
                return;
            S.Desired = LocalPort;
            if (!S.Started)
            {
                if (LocalPort == 0)
                    return;
                try
                {
                    std::thread{ WorkerLoop }.detach();
                    S.Started = true;
                }
                catch (std::system_error const&)
                {
                    S.Desired = 0;
                }
            }
            S.Wake.notify_all();
            if (S.Started)
                return;
        }
        Publish(EState::Unavailable, LocalPort, "could not start the UPnP thread");
    }

    Status Current()
    {
        Shared& S = SharedState();
        std::lock_guard Lock{ S.Mutex };
        return S.Published;
    }

    void Shutdown(std::chrono::milliseconds const Wait)
    {
        Shared& S = SharedState();
        std::unique_lock Lock{ S.Mutex };
        if (!S.Started || S.Stop)
            return;
        S.Stop = true;
        S.Wake.notify_all();
        S.Wake.wait_for(Lock, Wait, [&] { return S.Stopped; });
    }
}
