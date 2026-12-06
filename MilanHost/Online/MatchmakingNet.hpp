/**
 * @file        MilanHost/Online/MatchmakingNet.hpp
 * @header      OS networking and crypto used by matchmaking, behind a plain interface.
 *
 * The implementation is compiled without the SDK precompiled header, because that
 * header pulls in <Windows.h> with Winsock 1, which conflicts with Winsock 2,
 * WinHTTP, and IP Helper headers.
 */

#pragma once

#include <cstdint>
#include <functional>
#include <memory>
#include <span>
#include <string>
#include <vector>


namespace MatchmakingNet
{
    /** True when @p BaseUrl is an http:// or https:// URL with a host. */
    bool IsValidBaseUrl(std::string const& BaseUrl);

    struct HttpResult
    {
        int                         Status{ 0 };        // 0 when the request did not complete.
        std::string                 Body{};
        std::string                 Error{};            // Transport error description, if any.
    };

    /**
     * Performs a blocking HTTP(S) request.
     * @p Path starts with '/'. Empty @p Bearer and @p JsonBody are omitted.
     * Response bodies over 256 KiB are rejected.
     *
     * Requests share one WinHTTP session, so they reuse open keep-alive connections. HTTPS
     * requires TLS 1.2 or newer and a certificate Windows trusts. Redirects are never followed,
     * so a 3xx comes back as the status.
     */
    HttpResult Request(std::string const& BaseUrl, wchar_t const* Method, std::string const& Path,
        std::string const& Bearer, std::string const& JsonBody, int ReceiveTimeoutMs);

    /** True when @p Key can be sent by SetAccessKey: printable ASCII without spaces, at most 256 characters. */
    bool IsValidAccessKey(std::string const& Key);

    /**
     * Sends @p Key as the X-Milan-Access-Key header on requests to @p BaseUrl and to no other
     * server. An empty or invalid key removes that server's key. Other servers keep theirs.
     */
    void SetAccessKey(std::string const& BaseUrl, std::string const& Key);

    /**
     * Sets up the install id used when talking with matchmaker
     */
    void SetInstallId(std::string const& Id);

    /** The install key that is actually handed to matchmaker. May be empty if missing required info */
    std::string InstallKey(std::string const& Id, std::string const& BaseUrl);

    /** True when @p BaseUrl is plain http:// to a host other than this PC or a LAN address. */
    bool IsPlainHttpToRemote(std::string const& BaseUrl);

    /** Resolves the host part of @p BaseUrl to an IPv4 address in network byte order. */
    bool ResolveUrlHostIPv4(std::string const& BaseUrl, std::uint32_t& OutAddress, std::string& OutError);

    bool HmacSha256(std::span<std::uint8_t const> Key, std::span<std::uint8_t const> Data, std::span<std::uint8_t, 32> Out);

    /**
     * Canonical dotted-quad private IPv4 addresses of up adapters (RFC 1918, 100.64/10),
     * adapters with a default gateway first.
     */
    std::vector<std::string> LanIPv4Addresses(std::size_t Max);
    /** Private candidates must be on a local subnet or explicit on-link VPN route; never gateways/link-local. */
    bool IsSafePeerAddress(std::uint32_t AddressNetworkOrder, bool AllowLoopback = false);

    /** Local port of a bound IPv4 socket handle, or -1. */
    int LocalPort(std::uintptr_t SocketHandle);

    std::string FormatIPv4(std::uint32_t AddressNetworkOrder, std::uint16_t PortHostOrder);

    /**
     * Local control channel for other programs, such as an invite handler. It is a
     * message-mode named pipe that only the current Windows user can open, and remote
     * clients are rejected. Each connection sends one request message (at most 4 KiB)
     * and receives one reply message. @p Handler runs on the pipe's own thread.
     */
    struct ControlPipe;
    using PipeHandler = std::function<std::string(std::string const& Request)>;

    /** Serves \\.\pipe\<Name> on a detached thread. Returns null and sets @p OutError on failure. */
    std::shared_ptr<ControlPipe> StartControlPipe(std::wstring const& Name, PipeHandler Handler, std::string& OutError);

    /** Asks the pipe thread to exit. It never calls the handler afterwards. */
    void StopControlPipe(ControlPipe& Pipe);
}
