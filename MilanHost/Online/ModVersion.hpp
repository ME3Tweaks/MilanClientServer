#pragma once

#include <algorithm>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

#include "Online/PeerSecurity.hpp"

namespace ModVersion
{
    enum class Source { Metadata, Configuration, CommandLine };

    struct Result
    {
        std::string Version{};
        std::filesystem::path MetadataPath{};
        Source From{ Source::Metadata };
        std::string_view Error{};
    };

    // Read a single line, C++ style
    inline bool ReadLine(std::istream& input, std::string& line, std::size_t maximum)
    {
        line.clear();
        for (;;)
        {
            int const c = input.get();
            if (c == std::char_traits<char>::eof())
            {
                if (input.bad())
                {
                    return false;
                }
                break;
            }
            if (c == '\n')
            {
                break;
            }
            if (line.size() >= maximum) {
                return false;
            }
            line.push_back(static_cast<char>(c));
        }
        if (!line.empty() && line.back() == '\r')
        {
            line.pop_back();
        }
        return true;
    }

    // Leading dotted numbers of a version ("1.0.37-beta" -> 1,0,37); empty if it does not start with a digit.
    inline std::vector<std::uint32_t> NumericParts(std::string_view version)
    {
        std::vector<std::uint32_t> parts{};
        std::size_t i = 0;
        while (i < version.size() && version[i] >= '0' && version[i] <= '9')
        {
            std::uint64_t value = 0;
            while (i < version.size() && version[i] >= '0' && version[i] <= '9')
            {
                value = (std::min<std::uint64_t>)(value * 10 + static_cast<std::uint64_t>(version[i] - '0'), UINT32_MAX);
                ++i;
            }
            parts.push_back(static_cast<std::uint32_t>(value));
            if (i + 1 < version.size() && version[i] == '.')
            {
                ++i;
            }
            else
            {
                break;
            }
        }
        return parts;
    }

    // Numeric ordering of two versions; missing parts count as 0, and it is empty if either does not start with a digit.
    inline std::optional<int> Compare(std::string_view version, std::string_view baseline)
    {
        auto const lhs = NumericParts(version);
        auto const rhs = NumericParts(baseline);
        if (lhs.empty() || rhs.empty())
        {
            return std::nullopt;
        }
        std::size_t const count = (std::max)(lhs.size(), rhs.size());
        for (std::size_t i = 0; i < count; ++i)
        {
            std::uint32_t const a = i < lhs.size() ? lhs[i] : 0;
            std::uint32_t const b = i < rhs.size() ? rhs[i] : 0;
            if (a != b)
            {
                return a > b ? 1 : -1;
            }
        }
        return 0;
    }

    // Unparsable versions are never newer or equal.
    inline bool IsNewerThan(std::string_view version, std::string_view baseline)
    {
        std::optional<int> const order = Compare(version, baseline);
        return order && *order > 0;
    }

    inline bool IsSameVersion(std::string_view version, std::string_view baseline)
    {
        std::optional<int> const order = Compare(version, baseline);
        return order && *order == 0;
    }

    // Gets the _metacmm.txt for ProjectMilan
    inline std::filesystem::path MetadataPath(std::filesystem::path const& executable)
    {
        auto const gameRoot = executable.parent_path().parent_path().parent_path();
        if (!executable.is_absolute() || gameRoot.empty() || gameRoot == executable.root_path())
        {
            return {};
        }
        return gameRoot / L"BioGame" / L"DLC" / L"DLC_MOD_ProjectMilan" / L"_metacmm.txt";
    }

    // Gets a canonical guid from the text, ensuring it has correct dash patterns
    inline std::optional<std::string> CanonicalGuid(std::string_view text)
    {
        if (text.size() != 36)
        {
            return std::nullopt;
        }
        std::string guid(text);
        for (std::size_t i = 0; i < guid.size(); ++i)
        {
            char& c = guid[i];
            bool const dash = i == 8 || i == 13 || i == 18 || i == 23;
            if (dash)
            {
                if (c != '-')
                {
                    return std::nullopt;
                }
                continue;
            }
            if (c >= 'A' && c <= 'F')
            {
                c = static_cast<char>(c - 'A' + 'a');
            }
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return std::nullopt;
            }
        }
        return guid;
    }

    // Reads INSTALLSOURCE data from metacmm
    inline std::optional<std::string> ReadInstallSource(std::filesystem::path const& metadataPath)
    {
        constexpr std::string_view prefix = "[INSTALLSOURCE]";
        if (metadataPath.empty())
        {
            // Not found
            return std::nullopt;
        }
        std::ifstream input(metadataPath, std::ios::binary);
        std::string line;
        // find the line
        for (int count = 0; count < 256 && input.is_open() && ReadLine(input, line, 4096); ++count)
        {
            if (line.starts_with(prefix))
            {
                // it's this line, trim whitespace from the end and return the rest
                std::string_view value = std::string_view{ line }.substr(prefix.size());
                while (!value.empty() && (value.back() == ' ' || value.back() == '\t'))
                {
                    value.remove_suffix(1);
                }
                return CanonicalGuid(value);
            }
            if (input.eof())
            {
                break;
            }
        }
        return std::nullopt;
    }

    // Resolves the mod version by reading its _metacmm.txt
    inline Result Resolve(std::filesystem::path const& executable, std::string_view configured, std::optional<std::string> const& commandLine = std::nullopt)
    {
        Result result{};
        if (commandLine)
        {
            result.From = Source::CommandLine;
            result.Version = *commandLine;
        }
        else if (!configured.empty())
        {
            result.From = Source::Configuration;
            result.Version = configured;
        }
        else
        {
            result.MetadataPath = MetadataPath(executable);
            if (result.MetadataPath.empty())
            {
                result.Error = "could not resolve the running game's root from its executable";
                return result;
            }
            std::ifstream input(result.MetadataPath, std::ios::binary);
            if (!input.is_open())
            {
                result.Error = "could not open Project Milan's _metacmm.txt";
                return result;
            }
            // Version is on line 2
            std::string name;
            if (!ReadLine(input, name, 4096) || !ReadLine(input, result.Version, 65))
            {
                result.Version.clear();
                result.Error = "Project Milan's _metacmm.txt has unreadable or oversized header lines";
                return result;
            }
        }
        if (!PeerSecurity::IsModVersion(result.Version))
        {
            // Someone has tampered with it
            result.Version.clear();
            result.Error = "mod version must contain 1-64 printable ASCII characters without spaces";
        }
        return result;
    }
}
