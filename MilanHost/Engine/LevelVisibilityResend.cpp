#include <chrono>
#include <string>
#include <string_view>

#include <LESDK/Headers.hpp>
#include "Base/Logger.hpp"
#include "Engine/LevelVisibilityResend.hpp"


namespace LevelVisibilityResend
{
    namespace
    {
        using Clock = std::chrono::steady_clock;

        // Resend interval
        constexpr auto k_resendInterval = std::chrono::seconds{ 5 };

        // ServerMutate payload prefix
        constexpr std::wstring_view k_mutatePrefix = L"MilanLevels ";
        constexpr wchar_t k_separator = L'|';
        // Keeps each RPC well inside one packet
        constexpr std::size_t k_maxReportChars = 400;

        Clock::time_point g_nextResend{};

        UWorld* CurrentWorld()
        {
            return GWorld != nullptr ? *GWorld : nullptr;
        }

        bool IsHost(UWorld* const World)
        {
            return World != nullptr && World->NetDriver != nullptr && World->NetDriver->ServerConnection == nullptr;
        }

        UPackage* PackageOf(ULevel* const Level)
        {
            return Level != nullptr ? Level->GetOutermost()->Cast<UPackage>() : nullptr;
        }

        void SendReport(APlayerController* const Controller, std::wstring const& Names)
        {
            // We send through ServerMutate, which is a reliable communication channel.
            // We originally tried to send through same channel the game reports on but
            // the tester reported it didn't work and logs showed the server just discarded
            // them anyways
            std::wstring Message{ k_mutatePrefix };
            Message.append(Names);
            Controller->ServerMutate(FString{ Message.c_str() });
        }

        /// <summary>
        /// Reports visible levels a client has loaded to the server
        /// </summary>
        /// <param name="World"></param>
        /// <param name="WorldInfo"></param>
        void ReportVisibleLevels(UWorld* const World, AWorldInfo* const WorldInfo)
        {
            UEngine* const Engine = GEngine != nullptr ? *GEngine : nullptr;
            if (Engine == nullptr || Engine->GamePlayers.Count() == 0 || Engine->GamePlayers(0) == nullptr)
            {
                return;
            }
            APlayerController* const Controller = Engine->GamePlayers(0)->Actor;
            if (Controller == nullptr || Controller->Role != ROLE_AutonomousProxy)
            {
                return;
            }

            std::wstring Names{};
            auto const AddLevel = [&](ULevel* const Level)
                {
                    UPackage* const Package = PackageOf(Level);
                    if (Package == nullptr)
                    {
                        return;
                    }
                    // Get package name
                    std::wstring const Name{ static_cast<std::wstring_view>(Package->Name.ToString()) };
                    if (!Names.empty() && Names.size() + Name.size() + 1 > k_maxReportChars)
                    {
                        // Send packet and start a new one
                        SendReport(Controller, Names);
                        Names.clear();
                    }
                    if (!Names.empty())
                    {
                        // Add another separator character
                        Names.push_back(k_separator);
                    }
                    Names.append(Name);
                };

            AddLevel(World->PersistentLevel);
            for (ULevelStreaming* const Streaming : WorldInfo->StreamingLevels)
            {
                // Add a level to the list; bIsVisible is set once AddToWorld has finished
                if (Streaming != nullptr && Streaming->LoadedLevel != nullptr && Streaming->bIsVisible)
                {
                    AddLevel(Streaming->LoadedLevel);
                }
            }
            if (!Names.empty())
            {
                // Send last batch of level names
                SendReport(Controller, Names);
            }
        }

        /// <summary>
        /// Finds the given level in the current world's levels list, or null if not found
        /// </summary>
        /// <param name="World"></param>
        /// <param name="Name"></param>
        /// <returns></returns>
        ULevel* FindHostLevel(UWorld* const World, std::wstring_view const Name)
        {
            std::wstring const Wanted{ Name };
            for (ULevel* const Level : World->Levels)
            {
                UPackage* const Package = PackageOf(Level);
                if (Package != nullptr && Package->Name.ToString().Equals(Wanted.c_str(), true))
                {
                    return Level;
                }
            }
            return nullptr;
        }

        bool Contains(TArray<SFXName> const& Names, SFXName const& Name)
        {
            for (SFXName const& Entry : Names)
            {
                if (Entry == Name)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Applies the list of level names received from the client to the list of visible levels the connection knows about
        /// </summary>
        /// <param name="World"></param>
        /// <param name="Connection"></param>
        /// <param name="Names"></param>
        void ApplyReport(UWorld* const World, UNetConnection* const Connection, std::wstring_view Names)
        {
            while (!Names.empty())
            {
                // Get first name in the names string
                std::size_t const End = Names.find(k_separator);
                std::wstring_view const Name = Names.substr(0, End);
                Names = End == std::wstring_view::npos ? std::wstring_view{} : Names.substr(End + 1);

                // Find the package for the level
                UPackage* const Package = PackageOf(FindHostLevel(World, Name));
                if (Package == nullptr || Contains(Connection->ClientVisibleLevelNames, Package->Name))
                {
                    // Couldn't find it or client already has it visible
                    continue;
                }

                // Connection now knows about it
                Connection->ClientVisibleLevelNames.Add(Package->Name);

                APlayerController* const Player = Connection->Actor;
                MILAN_INFOW(ELOG_NetHooks, L"level %s marked visible for %s via client visibility RPC", *Package->Name.ToString(), Player != nullptr && Player->PlayerReplicationInfo != nullptr ? *Player->PlayerReplicationInfo->PlayerName : *Connection->GetName());
            }
        }
    }

    void Tick()
    {
        Clock::time_point const Now = Clock::now();
        if (Now < g_nextResend)
        {
            // Not time to send yet
            return;
        }
        g_nextResend = Now + k_resendInterval;

        // Abort if we're host (ServerConnection null)
        UWorld* const World = CurrentWorld();
        if (World == nullptr || World->NetDriver == nullptr || World->NetDriver->ServerConnection == nullptr)
        {
            return;
        }
        UEngine* const Engine = GEngine != nullptr ? *GEngine : nullptr;
        AWorldInfo* const WorldInfo = Engine != nullptr ? static_cast<UGameEngine*>(Engine)->GetCurrentWorldInfo() : nullptr;
        if (WorldInfo == nullptr)
        {
            return;
        }

        // Tell server about our visible levels
        ReportVisibleLevels(World, WorldInfo);
    }

    /// <summary>
    /// Handles reporting for RPC on ServerMutate
    /// </summary>
    /// <param name="Context"></param>
    /// <param name="Function"></param>
    /// <param name="Parms"></param>
    /// <returns></returns>
    bool OnProcessEvent(UObject* const Context, UFunction* const Function, void* const Parms)
    {
        static SFXName const k_serverMutate{ L"ServerMutate", 0 };
        if (!(Function->Name == k_serverMutate) || Parms == nullptr)
        {
            // Not ServerMutate
            return false;
        }

        UWorld* const World = CurrentWorld();
        // Only server can run this
        if (!IsHost(World) || !Context->IsA<APlayerController>())
        {
            return false;
        }

        auto const* const Params = static_cast<APlayerController_execServerMutate_Parms const*>(Parms);
        std::wstring_view const Message{ Params->MutateString.Chars(), Params->MutateString.Length() };
        if (!Message.starts_with(k_mutatePrefix))
        {
            // Not for us
            return false;
        }

        auto* const Controller = static_cast<APlayerController*>(Context);
        auto* const Connection = Controller->Player != nullptr ? Controller->Player->Cast<UNetConnection>() : nullptr;
        if (Connection != nullptr)
        {
            // Apply visibility info to the connection of the player controller that gave us this message
            ApplyReport(World, Connection, Message.substr(k_mutatePrefix.size()));
        }
        return true;
    }
}
