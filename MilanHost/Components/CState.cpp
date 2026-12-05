#include "Base/IOUtils.hpp"
#include "Base/Streams.hpp"
#include "Components/CCommands.hpp"
#include "Components/CMatchmaking.hpp"
#include "Components/CState.hpp"
#include "Engine/Intercept.hpp"
#include "Online/ChallengeStorage.hpp"
#include "Online/GalaxyStats.hpp"
#include "Online/MatchmakingNet.hpp"
#include "Online/MPProfile.hpp"
#include "Shell/ClientConfig.hpp"
#include "Version/SharedVersion.h"
#include <objbase.h>
#include <shellapi.h>
#include <thread>


namespace
{
    // GScreenShotRequest in MassEffectMultiplayer.exe. The viewport clears it after capture.
    constexpr auto k_screenshotRequestRva = 0x18B4F7C;
    UBOOL const* gp_screenshotRequest = nullptr;

    bool SaveLocalProfile()
    {
        ::RelativeTimer ProfileTimer{};

        auto* const Engine = (*GEngine)->Cast<USFXEngine>();
        if (Engine == nullptr ||
            Engine->MPSaveManager == nullptr ||
            Engine->MPSaveManager->OnlineSave == nullptr ||
            Engine->AccomplishmentManager == nullptr ||
            Engine->AccomplishmentManager->AccomplishmentStorage == nullptr)
        {
            MILAN_WARNW(ELOG_MultiProfile, L"local profile save failed: storage is uninitialized");
            return false;
        }

        ChallengeStorage::EnsureArrays(Engine->AccomplishmentManager);

        MPProfile Profile{ Engine };
        MemoryOutputStream ProfileStream{ 204800 };
        Profile.Serialize(ProfileStream);

        ::RelativeTimer DiskTimer{};
        bool const bSaved = ::TryWriteFileFullAtomic(Profile.GetProfilePath(), ProfileStream.View());

        if (bSaved)
        {
            MILAN_INFOW(ELOG_MultiProfile, L"local profile saved in %.3f ms (disk %.3f ms) (to %s)",
                ProfileTimer.GetMilliseconds(), DiskTimer.GetMilliseconds(), *Profile.GetProfilePath());
        }
        else
        {
            MILAN_WARNW(ELOG_MultiProfile, L"local profile save failed (to %s)",
                *Profile.GetProfilePath());
        }

        return bSaved;
    }

    struct SFXPRIMP_SetComputerName_Parms final
    {
        FString ComputerName;
    };

    bool IsSFXPRIMPSetComputerName(UStruct* const Node)
    {
        static FunctionNamedIntercept Intercept{};
        return Intercept.Applies(Node, L"SFXGameMPContent", L"SFXPRIMP", L"SetComputerName");
    }

    // Is the player remote?
    bool IsRemotePlayerPRI(UObject* const Context)
    {
        auto* const PRI = Context != nullptr ? Context->Cast<APlayerReplicationInfo>() : nullptr;
        auto* const Controller = PRI != nullptr && PRI->Owner != nullptr ? PRI->Owner->Cast<APlayerController>() : nullptr;
        return Controller != nullptr && (Controller->Player == nullptr || Controller->Player->Cast<ULocalPlayer>() == nullptr);
    }

    std::string ToUtf8(std::wstring_view const Text)
    {
        if (Text.empty())
            return {};
        int const Length = ::WideCharToMultiByte(CP_UTF8, 0, Text.data(), static_cast<int>(Text.size()), nullptr, 0, nullptr, nullptr);
        std::string Out(static_cast<std::size_t>(Length), '\0');
        ::WideCharToMultiByte(CP_UTF8, 0, Text.data(), static_cast<int>(Text.size()), Out.data(), Length, nullptr, nullptr);
        return Out;
    }

    FString FromUtf8(game::string const& Text)
    {
        FString Out{};
        // Empty custom-server/password values are normal, including with no TOML.
        // The SDK's UTF-8 converter asserts when asked to convert zero bytes.
        if (!Text.empty())
            Out.AppendUtf8(Text.c_str());
        return Out;
    }

    std::wstring_view TrimSpaces(std::wstring_view const Text)
    {
        auto const First = Text.find_first_not_of(L" \t");
        if (First == std::wstring_view::npos)
            return {};
        return Text.substr(First, Text.find_last_not_of(L" \t") - First + 1);
    }

    // MilanNetConfigBridge.ApplySettings results; keep in step with its constants.
    enum ENetConfigApplyResult : int
    {
        NETCONFIG_APPLY_OK                  = 0,
        NETCONFIG_APPLY_INVALID_NAME        = 1,
        NETCONFIG_APPLY_INVALID_SERVER      = 2,
        NETCONFIG_APPLY_SAVE_FAILED         = 3,
        NETCONFIG_APPLY_INVALID_PASSWORD    = 4,
    };

    struct MilanNetConfigBridge_JoinByCode_Parms final
    {
        FString Code;
        // Todo: matchmaking server
    };

    struct MilanNetConfigBridge_SetQuickMatchExpandedLobbies_Parms final
    {
        int IncludeExpanded;
    };

    struct MilanNetConfigBridge_GalaxyMap_Parms final
    {
        int MapId;
    };

    struct MilanNetConfigBridge_ApplySettings_Parms final
    {
        FString PlayerName;
        int Matchmaking;
        int UseCustomServer;
        FString CustomServer;
        FString ServerPassword;
    };

    // Saves the profile name to MP_Profile and the matchmaking settings to MilanHost.toml, then
    // switches the running game to the selected matchmaker.
    int ApplyNetConfig(MilanNetConfigBridge_ApplySettings_Parms const& Params)
    {
        if (gp_clientConfig == nullptr)
            return NETCONFIG_APPLY_SAVE_FAILED;

        // The screen is read-only outside the multiplayer menu; this covers any other caller.
        if (COMPONENT(CMatchmaking).IsInSession())
        {
            MILAN_WARNW(ELOG_MultiProfile, L"multiplayer settings not saved: other players are connected");
            return NETCONFIG_APPLY_SAVE_FAILED;
        }

        // Same rules every client applies to replicated names
        std::wstring_view const Typed{ Params.PlayerName.Chars(), static_cast<std::size_t>(Params.PlayerName.Length()) };
        FString const Name = MPProfile::SanitizePlayerName(MPProfile::UsesNameSanitization() ? Typed : TrimSpaces(Typed));
        if (Name.Empty())
        {
            return NETCONFIG_APPLY_INVALID_NAME;
        }

        ClientConfig Next = *gp_clientConfig;
        std::string const Url = ToUtf8(TrimSpaces(Params.CustomServer));
        std::string const Password = ToUtf8(Params.ServerPassword);
        Next.MatchmakerEnabled = Params.Matchmaking != 0;
        // The default server is never stored as a custom one, so the screen never shows it.
        bool const bDefaultUrl = Url == k_defaultMatchmakerUrl;
        Next.MatchmakerCustom = Params.UseCustomServer != 0 && !bDefaultUrl;
        Next.MatchmakerCustomUrl = bDefaultUrl ? "" : Url.c_str();
        Next.MatchmakerPassword = Password.c_str();
        if (Next.MatchmakerEnabled && Next.MatchmakerCustom)
        {
            if (!MatchmakingNet::IsValidBaseUrl(Url))
                return NETCONFIG_APPLY_INVALID_SERVER;
            if (!MatchmakingNet::IsValidAccessKey(Password))
                return NETCONFIG_APPLY_INVALID_PASSWORD;
        }
        Next.MatchmakerUrl = Next.SelectedMatchmakerUrl();

        bool const bMatchmakingChanged = Next.MatchmakerEnabled != gp_clientConfig->MatchmakerEnabled
            || Next.MatchmakerCustom != gp_clientConfig->MatchmakerCustom
            || Next.MatchmakerCustomUrl != gp_clientConfig->MatchmakerCustomUrl
            || Next.MatchmakerPassword != gp_clientConfig->MatchmakerPassword;
        if (bMatchmakingChanged)
        {
            // Saving next to MP_Profile migrates a game-folder file, which is then no longer read
            game::string Error{};
            std::wstring const ConfigPath = GetConfigPath();
            if (!Next.TryWriteMatchmaker(GetLoadConfigPath(), ConfigPath, Error))
            {
                MILAN_WARNW(ELOG_Matchmaking, L"could not save matchmaking settings to %s: %S", ConfigPath.c_str(), Error.c_str());
                return NETCONFIG_APPLY_SAVE_FAILED;
            }

            bool const bServerChanged = Next.MatchmakerUrl != gp_clientConfig->MatchmakerUrl
                || Next.SelectedAccessKey() != gp_clientConfig->SelectedAccessKey();
            *gp_clientConfig = Next;
            if (bServerChanged)
                COMPONENT(CMatchmaking).ApplySettings(Next.MatchmakerUrl.c_str(), Next.SelectedAccessKey().c_str());
        }

        if (!MPProfile::GetPlayerName().Equals(Name))
        {
            FString const Previous = MPProfile::GetPlayerName();
            MPProfile::SetPlayerName(Name);
            if (!SaveLocalProfile())
            {
                MPProfile::SetPlayerName(Previous);
                return NETCONFIG_APPLY_SAVE_FAILED;
            }
            MILAN_INFOW(ELOG_MultiProfile, L"profile name changed to %s", *Name);
        }
        return NETCONFIG_APPLY_OK;
    }

    // SFXGameContent_Milan.MilanNetConfigBridge: the multiplayer settings screen's reads and saves.
    // Returns false for any other function.
    bool HandleNetConfigBridge(FFrame* const Stack, void* const Result)
    {
        // Cheap class check first; this runs for every script call.
        static SFXName const k_class{ L"MilanNetConfigBridge", 0 };
        static SFXName const k_package{ L"SFXGameContent_Milan", 0 };
        UStruct* const Node = Stack->Node;
        if (Node->Outer == nullptr || !(Node->Outer->Name == k_class))
            return false;
        UPackage* const Package = Node->GetOutermost();
        if (Package == nullptr || !(Package->Name == k_package))
            return false;

        static SFXName const k_isAvailable{ L"IsAvailable", 0 };
        static SFXName const k_canApplySettings{ L"CanApplySettings", 0 };
        static SFXName const k_getPlayerName{ L"GetPlayerName", 0 };
        static SFXName const k_getDefaultPlayerName{ L"GetDefaultPlayerName", 0 };
        static SFXName const k_isMatchmakingEnabled{ L"IsMatchmakingEnabled", 0 };
        static SFXName const k_isCustomServer{ L"IsCustomServer", 0 };
        static SFXName const k_getCustomServer{ L"GetCustomServer", 0 };
        static SFXName const k_getServerPassword{ L"GetServerPassword", 0 };
        static SFXName const k_applySettings{ L"ApplySettings", 0 };
        static SFXName const k_joinByCode{ L"JoinByCode", 0 };
        static SFXName const k_isJoiningByCode{ L"IsJoiningByCode", 0 };
        static SFXName const k_cancelJoinByCode{ L"CancelJoinByCode", 0 };
        static SFXName const k_setQuickMatchExpandedLobbies{ L"SetQuickMatchExpandedLobbies", 0 };
        static SFXName const k_getModVersion{ L"GetModVersion", 0 };
        static SFXName const k_requestGalaxyStats{ L"RequestGalaxyStats", 0 };
        static SFXName const k_getGalaxyPlayers{ L"GetGalaxyPlayers", 0 };
        static SFXName const k_getGalaxyMapLobbies{ L"GetGalaxyMapLobbies", 0 };
        static SFXName const k_getGalaxyMapPlayers{ L"GetGalaxyMapPlayers", 0 };
        static SFXName const k_getGalaxyFullPopulation{ L"GetGalaxyFullPopulation", 0 };
        static SFXName const k_getGalaxyMaxBaseTint{ L"GetGalaxyMaxBaseTint", 0 };

        auto const ReturnBool = [Result](bool const bValue) { if (Result != nullptr) *static_cast<UBOOL*>(Result) = bValue ? TRUE : FALSE; };
        auto const ReturnString = [Result](FString const& Value) { if (Result != nullptr) *static_cast<FString*>(Result) = Value; };
        auto const ReturnInt = [Result](int const Value)
            {
                if (Result != nullptr)
                {
                    *static_cast<int*>(Result) = Value;
                }
            };
        auto const ReturnFloat = [Result](float const Value)
            {
                if (Result != nullptr)
                {
                    *static_cast<float*>(Result) = Value;
                }
            };
        // -1: no counts for this map (or none at all)
        auto const MapCount = [Stack](bool const bLobbies)
            {
                auto const& Params = *reinterpret_cast<MilanNetConfigBridge_GalaxyMap_Parms const*>(Stack->Locals);
                GalaxyStats::Snapshot const* const Stats = COMPONENT(CMatchmaking).GalaxySnapshot();
                if (Stats == nullptr)
                {
                    return -1;
                }
                for (GalaxyStats::MapCount const& Map : Stats->Maps)
                {
                    if (Map.MapId == Params.MapId)
                    {
                        return bLobbies ? Map.Lobbies : Map.Players;
                    }
                }
                return 0;
            };

        SFXName const& Function = Node->Name;
        ClientConfig const* const Config = gp_clientConfig;
        if (Function == k_isAvailable)
            ReturnBool(Config != nullptr);
        else if (Function == k_canApplySettings)
            ReturnBool(Config != nullptr && !COMPONENT(CMatchmaking).IsInSession());
        else if (Function == k_getPlayerName)
            ReturnString(MPProfile::GetPlayerName());
        else if (Function == k_getDefaultPlayerName)
            ReturnString(MPProfile::GetDefaultPlayerName());
        else if (Function == k_isMatchmakingEnabled)
            ReturnBool(Config == nullptr || Config->MatchmakerEnabled);
        else if (Function == k_isCustomServer)
            ReturnBool(Config != nullptr && Config->MatchmakerCustom);
        else if (Function == k_getCustomServer)
            ReturnString(Config != nullptr ? FromUtf8(Config->MatchmakerCustomUrl) : FString{});
        else if (Function == k_getServerPassword)
            ReturnString(Config != nullptr ? FromUtf8(Config->MatchmakerPassword) : FString{});
        else if (Function == k_applySettings)
        {
            int const Applied = ApplyNetConfig(*reinterpret_cast<MilanNetConfigBridge_ApplySettings_Parms const*>(Stack->Locals));
            if (Result != nullptr)
                *static_cast<int*>(Result) = Applied;
        }
        else if (Function == k_joinByCode)
        {
            // From JoinMatch dialog
            auto const& Params = *reinterpret_cast<MilanNetConfigBridge_JoinByCode_Parms const*>(Stack->Locals);
            CMatchmaking::EJoinCodeResult const Joined = Config == nullptr
                // No configuration for matchmaking
                ? CMatchmaking::EJoinCodeResult::Unavailable
                // Queue the join
                : COMPONENT(CMatchmaking).QueueJoinCode(ToUtf8(TrimSpaces(Params.Code)));
            if (Result != nullptr) {
                // Set result value
                *static_cast<int*>(Result) = static_cast<int>(Joined);
            }
        }
        else if (Function == k_isJoiningByCode)
        {
            // Polled by the Joining box
            ReturnBool(COMPONENT(CMatchmaking).IsRedeemingJoinCode());
        }
        else if (Function == k_cancelJoinByCode)
        {
            COMPONENT(CMatchmaking).CancelJoinCode();
        }
        else if (Function == k_setQuickMatchExpandedLobbies)
        {
            // Hooked method to set MilanHost's transient value for expanded lobbies
            // This method is called by unrealscript before all matchmaking searches
            auto const& Params = *reinterpret_cast<MilanNetConfigBridge_SetQuickMatchExpandedLobbies_Parms const*>(Stack->Locals);
            COMPONENT(CMatchmaking).SetQuickMatchExpandedLobbies(Params.IncludeExpanded != 0);
        }
        else if (Function == k_getModVersion)
        {
            ReturnString(FromUtf8(game::string{ COMPONENT(CMatchmaking).DisplayVersion().c_str() }));
        }
        else if (Function == k_requestGalaxyStats)
        {
            ReturnInt(COMPONENT(CMatchmaking).RequestGalaxyStats());
        }
        else if (Function == k_getGalaxyPlayers)
        {
            GalaxyStats::Snapshot const* const Stats = COMPONENT(CMatchmaking).GalaxySnapshot();
            ReturnInt(Stats != nullptr ? Stats->Players : -1);
        }
        else if (Function == k_getGalaxyMapLobbies)
        {
            ReturnInt(MapCount(true));
        }
        else if (Function == k_getGalaxyMapPlayers)
        {
            ReturnInt(MapCount(false));
        }
        else if (Function == k_getGalaxyFullPopulation)
        {
            GalaxyStats::Snapshot const* const Stats = COMPONENT(CMatchmaking).GalaxySnapshot();
            ReturnInt(Stats != nullptr ? Stats->FullPopulation : 0);
        }
        else if (Function == k_getGalaxyMaxBaseTint)
        {
            GalaxyStats::Snapshot const* const Stats = COMPONENT(CMatchmaking).GalaxySnapshot();
            ReturnFloat(Stats != nullptr ? Stats->MaxBaseTint : 0.f);
        }
        else
            return false;
        return true;
    }

    struct MilanPatchNotesBridge_OpenNotesURL_Parms final
    {
        FString sURL;
    };

    // Only a plain http(s) URL goes to the shell
    bool IsWebUrl(std::wstring_view const Url)
    {
        constexpr std::size_t k_maxLength = 2048;
        auto const HasScheme = [Url](std::wstring_view const Scheme)
            {
                return Url.size() > Scheme.size() && ::_wcsnicmp(Url.data(), Scheme.data(), Scheme.size()) == 0;
            };
        if (Url.size() > k_maxLength || !(HasScheme(L"https://") || HasScheme(L"http://")))
        {
            return false;
        }
        for (wchar_t const C : Url)
        {
            if (C <= 0x20 || C == 0x7F || C == L'"')
            {
                return false;
            }
        }
        return true;
    }

    // Opens the URL in the system browser
    bool OpenNotesUrl(std::wstring_view const Url)
    {
        if (!IsWebUrl(Url))
        {
            MILAN_WARNW(ELOG_General, L"patch notes URL refused: %.*s", static_cast<int>(Url.size()), Url.data());
            return false;
        }
        MILAN_INFOW(ELOG_General, L"opening patch notes %.*s", static_cast<int>(Url.size()), Url.data());
        std::thread{ [Target = std::wstring{ Url }]
            {
                HRESULT const Com = ::CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
                auto const Code = reinterpret_cast<INT_PTR>(::ShellExecuteW(nullptr, L"open", Target.c_str(), nullptr, nullptr, SW_SHOWNORMAL));
                if (Code <= 32)
                {
                    MILAN_WARNW(ELOG_General, L"could not open the patch notes (ShellExecute %lld)", static_cast<long long>(Code));
                }
                if (SUCCEEDED(Com))
                {
                    ::CoUninitialize();
                }
            } }.detach();
        return true;
    }

    // Hooks the patch notes method calls from unreal
    bool HandlePatchNotesBridge(FFrame* const Stack, void* const Result)
    {
        static SFXName const k_class{ L"MilanPatchNotesBridge", 0 };
        static SFXName const k_package{ L"SFXGameContent_Milan", 0 };
        UStruct* const Node = Stack->Node;
        if (Node->Outer == nullptr || !(Node->Outer->Name == k_class))
        {
            return false;
        }
        UPackage* const Package = Node->GetOutermost();
        if (Package == nullptr || !(Package->Name == k_package))
        {
            return false;
        }

        static SFXName const k_requestServerNotice{ L"RequestServerNotice", 0 };
        static SFXName const k_getServerNotice{ L"GetServerNotice", 0 };
        static SFXName const k_markServerNoticeRead{ L"MarkServerNoticeRead", 0 };
        static SFXName const k_releaseServerNotice{ L"ReleaseServerNotice", 0 };
        static SFXName const k_openNotesURL{ L"OpenNotesURL", 0 };

        SFXName const& Function = Node->Name;
        if (Function == k_requestServerNotice)
        {
            COMPONENT(CMatchmaking).RequestServerNotice();
        }
        else if (Function == k_getServerNotice)
        {
            if (Result != nullptr)
            {
                std::wstring const Text = COMPONENT(CMatchmaking).ServerNoticeText();
                *static_cast<FString*>(Result) = Text.empty() ? FString{} : FString{ Text.c_str() };
            }
        }
        else if (Function == k_markServerNoticeRead)
        {
            COMPONENT(CMatchmaking).MarkServerNoticeRead();
        }
        else if (Function == k_releaseServerNotice)
        {
            COMPONENT(CMatchmaking).ReleaseServerNotice();
        }
        else if (Function == k_openNotesURL)
        {
            auto const& Params = *reinterpret_cast<MilanPatchNotesBridge_OpenNotesURL_Parms const*>(Stack->Locals);
            bool const bOpened = OpenNotesUrl(std::wstring_view{ Params.sURL.Chars(), static_cast<std::size_t>(Params.sURL.Length()) });
            if (Result != nullptr)
            {
                *static_cast<UBOOL*>(Result) = bOpened ? TRUE : FALSE;
            }
        }
        else
        {
            return false;
        }
        return true;
    }
}


// ! CState implementation.
// ========================================

bool CState::Initialize(::LESDK::Initializer& Context)
{
    gp_screenshotRequest = Context.ResolveTyped<UBOOL const>(::LESDK::Address::FromOffset(k_screenshotRequestRva));
    MILAN_DEBUGW(ELOG_Startup, L"component '%s' initialized", k_typeName);
    return true;
}

void CState::Terminate(::LESDK::Initializer& Context)
{
    MILAN_UNUSED(Context);
    MILAN_DEBUGW(ELOG_Teardown, L"component '%s' terminating", k_typeName);

    FunctionStructIntercept::CleanupRegistered();
}

void CState::On_VectoredException(void* const Address, DWORD const Code, _EXCEPTION_POINTERS* const Exceptions)
{
    MILAN_UNUSED_3(Address, Code, Exceptions);
}

bool CState::On_UObject_ProcessInternal_Pre(UObject* const Context, FFrame* const Stack, void* const Result)
{
    MILAN_UNUSED_3(Context, Stack, Result);

    // Default code for this in SFXGame does nothing. We hook it here to provide
    // a native implementation for it instead
    static FunctionNamedIntercept MilanProfileSaveBridge_WriteProfile{};
    if (MilanProfileSaveBridge_WriteProfile.Applies(Stack->Node, L"SFXGameContent_MilanBase", L"MilanProfileSaveBridge", L"WriteProfile"))
    {
        if (Result != nullptr)
        {
            *static_cast<UBOOL*>(Result) = SaveLocalProfile() ? TRUE : FALSE;
        }

        return false;
    }

    // Native hook for getting milan host version
    static FunctionNamedIntercept MilanHostVersion_GetVersion{};
    if (MilanHostVersion_GetVersion.Applies(Stack->Node, L"SFXGameContent_MilanBase", L"MilanHostVersion", L"GetVersion"))
    {
        if (Result != nullptr)
        {
            *static_cast<int*>(Result) = ASI_VERSION;
        }

        return false;
    }

    static FunctionNamedIntercept SFXHUDMP_IsScreenshotPending{};
    if (SFXHUDMP_IsScreenshotPending.Applies(Stack->Node,
        L"SFXGameMPContent", L"SFXHUDMP", L"IsScreenshotPending"))
    {
        if (Result != nullptr)
            *static_cast<UBOOL*>(Result) = gp_screenshotRequest != nullptr && *gp_screenshotRequest != 0 ? TRUE : FALSE;

        return false;
    }

    if (HandleNetConfigBridge(Stack, Result))
        return false;
    if (HandlePatchNotesBridge(Stack, Result))
    {
        return false;
    }

    if (Stack->Node->Name.ToString() == L"ConfirmExitLobby" ||
        Stack->Node->Name.ToString() == L"ConfirmExitPopupCallback" ||
        Stack->Node->Name.ToString() == L"ExitMultiplayer")
    {
        if (MPProfile::IsProfileLoaded())
        {
            MILAN_INFOW(ELOG_MultiProfile,
                L"saving profile before exit function '%s'",
                *Stack->Node->Name.ToString());
            SaveLocalProfile();
        }
    }

    // Ensure name is always the profile name, falling back to Windows account as last resort
    static bool bLoggedWindowsUserName = false;
    static bool bLoggedProfilePlayerName = false;
    if (IsSFXPRIMPSetComputerName(Stack->Node))
    {
        auto* const Params = reinterpret_cast<SFXPRIMP_SetComputerName_Parms*>(Stack->Locals);
        if (Params != nullptr && !IsRemotePlayerPRI(Context))
        {
            FString const& ProfilePlayerName = MPProfile::GetPlayerName();
            if (!ProfilePlayerName.Empty())
            {
                Params->ComputerName = ProfilePlayerName;
                if (!bLoggedProfilePlayerName)
                {
                    bLoggedProfilePlayerName = true;
                    MILAN_TRACEW(ELOG_MultiProfile, L"using MP_Profile name for lobby player name: %s",
                                 *Params->ComputerName);
                }
            }
            else if (!MPProfile::GetDefaultPlayerName().Empty())
            {
                Params->ComputerName = MPProfile::GetDefaultPlayerName();
                if (!bLoggedWindowsUserName)
                {
                    bLoggedWindowsUserName = true;
                    MILAN_TRACEW(ELOG_MultiProfile, L"using Windows account name for lobby player name: %s",
                                 *Params->ComputerName);
                }
            }
        }
    }

    // LMP's challenge reward uses profile setting 92, but the offline profile may not
    // have a cached row for it. Add the row before the game's setter updates the cache.
    static FunctionStructIntercept SFXAccomplishmentStorage_SetCurrentReward{};
    if (SFXAccomplishmentStorage_SetCurrentReward.Applies(
            Stack->Node, L"Function SFXGame.SFXAccomplishmentStorage.SetCurrentReward"))
    {
        auto* const AccomplishmentStorage = Context->Cast<USFXAccomplishmentStorage>();
        if (AccomplishmentStorage != nullptr && AccomplishmentStorage->CachedOnlinePlayerStorage != nullptr)
            AccomplishmentStorage->CachedOnlinePlayerStorage->AddSettingInt(CSF_CurrentReward);
        else
            MILAN_WARNW(ELOG_MultiProfile, L"cannot add current reward profile setting before storage is initialized");
    }

    static SFXName s_sfxAccomplishmentManager{};
    if (s_sfxAccomplishmentManager == SFXName()) [[unlikely]]
        s_sfxAccomplishmentManager = SFXName(L"SFXAccomplishmentManager", 0);

    if (Stack->Node->Outer != nullptr && Stack->Node->Outer->Name == s_sfxAccomplishmentManager)
    {
        ChallengeStorage::EnsureArrays(Context->Cast<USFXAccomplishmentManager>());
    }

    if (MPProfile::IsProfileLoaded())
    {
        static FunctionStructIntercept SFXAccomplishmentStorage_ReadFromStorage{};
        if (SFXAccomplishmentStorage_ReadFromStorage.Applies(Stack->Node, L"Function SFXGame.SFXAccomplishmentStorage.ReadFromStorage"))
        {
            MILAN_INFOW(ELOG_MultiProfile, L"skipping ReadFromStorage: profile already loaded");
            return false;
        }
    }

    return true;
}

void CState::On_UObject_ProcessInternal_Post(UObject* const Context, FFrame* const Stack, void* const Result)
{
    MILAN_UNUSED_3(Context, Stack, Result);

    // The lobby reads DisplayName, while in-match UI reads PlayerReplicationInfo.PlayerName.
    if (IsSFXPRIMPSetComputerName(Stack->Node))
    {
        auto* const Params = reinterpret_cast<SFXPRIMP_SetComputerName_Parms*>(Stack->Locals);
        auto* const PRI = Context != nullptr ? Context->Cast<ASFXPRI_NativeBase>() : nullptr;
        if (Params != nullptr && PRI != nullptr && !Params->ComputerName.Empty())
        {
            PRI->eventSetPlayerName(Params->ComputerName);
            static bool bLoggedPlayerName = false;
            if (!bLoggedPlayerName)
            {
                bLoggedPlayerName = true;
                MILAN_TRACEW(ELOG_MultiProfile, L"set in-game PlayerName to %s", *PRI->PlayerName);
            }
        }
    }

    // Older packages lack the local completion bridge. Retain their disk-save hooks;
    // patched packages have already committed before dispatching their callbacks.
    static FunctionStructIntercept SFXSaveManagerMP_SaveRecordsImpl{};
    static FunctionStructIntercept SFXAccomplishmentStorage_Write{};
    bool const bSaveRecords = SFXSaveManagerMP_SaveRecordsImpl.Applies(Stack->Node, L"Function SFXGame.SFXSaveManagerMP.SaveRecordsImpl");
    bool const bWriteAccomplishments = SFXAccomplishmentStorage_Write.Applies(Stack->Node, L"Function SFXGame.SFXAccomplishmentStorage.Write");
    // MilanProfileSaveBridge is in SFXGame, so it won't unload
    // So once we find class pointer we can just cache it
    static UClass* s_profileSaveBridge = nullptr;
    if ((bSaveRecords || bWriteAccomplishments) && s_profileSaveBridge == nullptr) {
        s_profileSaveBridge = HijackUtils::FindClass(SFXName(L"MilanProfileSaveBridge", 0));
    }
    if ((bSaveRecords || bWriteAccomplishments) && s_profileSaveBridge == nullptr)
    {
        MILAN_TRACEW(ELOG_MultiProfile, L"profile save after %s", bSaveRecords
            ? L"SFXSaveManagerMP.SaveRecordsImpl" : L"SFXAccomplishmentStorage.Write");

        SaveLocalProfile();
    }

    static FunctionStructIntercept SFXSaveManagerMP_Initialize{};
    if (SFXSaveManagerMP_Initialize.Applies(Stack->Node, L"Function SFXGame.SFXSaveManagerMP.Initialize"))
    {
        static USFXSaveManagerMP* s_loadedSaveManager = nullptr;
        static USFXOnlineSaveGameMP* s_loadedOnlineSave = nullptr;

        MILAN_TRACEW(ELOG_MultiProfile, L"intercepted SFXGame.SFXSaveManagerMP.Initialize:");

        auto* const Engine = (*GEngine)->Cast<USFXEngine>();
        auto* const SaveManager = Context != nullptr ? Context->Cast<USFXSaveManagerMP>() : (Engine != nullptr ? Engine->MPSaveManager : nullptr);
        auto* const OnlineSave = SaveManager != nullptr ? SaveManager->OnlineSave : nullptr;

        if (OnlineSave != nullptr &&
            SaveManager == s_loadedSaveManager &&
            OnlineSave == s_loadedOnlineSave)
        {
            MILAN_INFOW(ELOG_MultiProfile, L"profile already loaded for this save manager; skipping deserialization");
            ChallengeStorage::EnsureArrays(Engine != nullptr ? Engine->AccomplishmentManager : nullptr);
        }
        else
        {
            MPProfile Profile{ Engine };
            Profile.PrepareCharacterStorage();

            FString const ProfilePath = MPProfile::GetLoadProfilePathStatic();
            ::game::vector<BYTE> ProfileBuffer{};

            if (!::ReadFileFull(ProfilePath, ProfileBuffer))
            {
                MILAN_WARNW(ELOG_MultiProfile, L"profile '%s' is empty or missing, skipping deserialization", *ProfilePath);
                MPProfile::MarkProfileLoaded();
            }
            else
            {
                ::RelativeTimer ProfileTimer{};
                MemoryInputStream ProfileStream{ std::move(ProfileBuffer) };
                Profile.Deserialize(ProfileStream);
                MILAN_INFOW(ELOG_MultiProfile, L"profile loaded from %s in %.3f ms", *ProfilePath, ProfileTimer.GetMilliseconds());
            }

            s_loadedSaveManager = SaveManager;
            s_loadedOnlineSave = OnlineSave;
        }
    }

    static FunctionStructIntercept SFXAccomplishmentManager_LoadStorageData{};
    if (SFXAccomplishmentManager_LoadStorageData.Applies(Stack->Node, L"Function SFXGame.SFXAccomplishmentManager.LoadStorageData"))
    {
        ChallengeStorage::EnsureArrays(Context->Cast<USFXAccomplishmentManager>());
    }

    static FunctionStructIntercept SFXAccomplishmentManager_SetAccomplishmentCompleted{};
    if (SFXAccomplishmentManager_SetAccomplishmentCompleted.Applies(Stack->Node, L"Function SFXGame.SFXAccomplishmentManager.SetAccomplishmentCompleted"))
    {
        auto* const Manager = Context->Cast<USFXAccomplishmentManager>();
        auto const* const Parms = reinterpret_cast<USFXAccomplishmentManager_execSetAccomplishmentCompleted_Parms const*>(Stack->Locals);
        if (Manager != nullptr && Parms != nullptr)
        {
            ChallengeStorage::OnGroupCompleted(Manager, Parms->AccomplishmentName);
        }
    }

    static FunctionStructIntercept SFXAccomplishmentManager_SetGrinderProgress{};
    if (SFXAccomplishmentManager_SetGrinderProgress.Applies(Stack->Node, L"Function SFXGame.SFXAccomplishmentManager.SetGrinderAccomplishmentProgressWithUpdate"))
    {
        auto const* const Parms = reinterpret_cast<USFXAccomplishmentManager_execSetGrinderAccomplishmentProgressWithUpdate_Parms const*>(Stack->Locals);
        if (Parms != nullptr) [[likely]]
        {
            ChallengeStorage::OnGrinderProgressUpdated(
                Context->Cast<USFXAccomplishmentManager>(),
                Parms->AccomplishmentProgressName,
                Parms->Progress,
                Parms->ReturnValue != 0);
        }
    }
}

void CState::On_UWorld_Tick(UWorld* const Context, int const Unknown, float const Delta)
{
    MILAN_UNUSED_3(Context, Unknown, Delta);
}

void CState::CommitProfileImmediately()
{
    SaveLocalProfile();
}
