/**
 * @file        MilanHost/Online/PortMapping.hpp
 * @header      UPnP port mapping for the UE3 game socket, run on a background thread.
 *
 * The implementation uses miniupnpc and Winsock 2, so it is compiled without the SDK
 * precompiled header (see MatchmakingNet.hpp).
 */

#pragma once

#include <chrono>
#include <cstdint>
#include <string>


namespace PortMapping
{
    enum class EState
    {
        Idle,           // No port requested.
        Working,        // Looking for the router or adding the mapping.
        Mapped,         // The router forwards ExternalPort to LocalPort.
        Unavailable,    // No usable router, or it refused; Detail says why.
    };

    struct Status
    {
        EState                      State{ EState::Idle };
        std::uint16_t               LocalPort{ 0 };
        std::uint16_t               ExternalPort{ 0 };
        std::uint32_t               ExternalAddress{ 0 };   // Network byte order; 0 when the router did not say.
        std::string                 Detail{};
        std::uint64_t               Revision{ 0 };          // Changes with every update.
    };

    /** Maps UDP @p LocalPort on the router, replacing any mapping held. 0 releases it. */
    void Request(std::uint16_t LocalPort);

    Status Current();

    /** Releases the mapping and stops the worker, waiting at most @p Wait for the router. */
    void Shutdown(std::chrono::milliseconds Wait);
}
