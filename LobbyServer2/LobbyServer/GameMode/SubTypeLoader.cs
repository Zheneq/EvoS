using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Network.Static;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CentralServer.LobbyServer.Gamemode;

// Builds a game type's SubTypeSnapshot from its config files, under the config directory:
// - the sub types (GameSubTypes/<file>.json), which it must have;
// - the asymmetric sub types (GameSubTypes/Asymmetric<game type>.json), if it has any;
// - the matchmaking config (Matchmaking/<game type>.json), if it has one; the defaults otherwise.
// A game type that has an asymmetric sub types or matchmaking config file can do without it: missing, it is reported
// and taken for none.
public static class SubTypeLoader
{
    // The game types whose sub types come from config files
    public static readonly ImmutableArray<GameType> GameTypes = [GameType.PvP, GameType.Coop, GameType.Custom];

    // The files the game type's sub types are built from, the ones it may do without included
    public static IEnumerable<string> FilesOf(GameType gameType)
    {
        return new[] { SubTypesFile(gameType), AsymmetricSubTypesFile(gameType), MatchmakingConfigFile(gameType) }
            .Where(file => file is not null);
    }

    private static string SubTypesFile(GameType gameType) => gameType switch
    {
        GameType.PvP => "GameSubTypes/DeathMatch.json",
        GameType.Coop => "GameSubTypes/Coop.json",
        GameType.Custom => "GameSubTypes/Custom.json",
        _ => null,
    };

    private static string AsymmetricSubTypesFile(GameType gameType) => gameType switch
    {
        GameType.PvP => "GameSubTypes/AsymmetricPvP.json",
        _ => null,
    };

    private static string MatchmakingConfigFile(GameType gameType) => gameType switch
    {
        GameType.PvP => "Matchmaking/PvP.json",
        _ => null,
    };

    // Throws if the game type has no sub types file, a file it has cannot be read or parsed, or two of its sub types have
    // one name. reportError is told of an asymmetric sub type that cannot be registered, which is left out, and of a
    // file the game type can do without that is missing.
    public static SubTypeSnapshot Load(IConfigFiles files, GameType gameType, Action<string> reportError)
    {
        string subTypesFile = SubTypesFile(gameType)
                              ?? throw new ArgumentException($"{gameType} has no sub types file", nameof(gameType));
        string subTypesText = files.ReadText(subTypesFile)
                              ?? throw new FileNotFoundException($"{subTypesFile} not found", subTypesFile);
        List<GameSubType> subTypes = Deserialize<List<GameSubType>>(subTypesText) ?? [];
        // The matchmakers, the asymmetric sub types and the bans find a sub type by its name
        string duplicate = subTypes
            .GroupBy(subType => subType.LocalizedName)
            .FirstOrDefault(sameName => sameName.Count() > 1)
            ?.Key;
        if (duplicate is not null)
        {
            throw new InvalidDataException($"{subTypesFile} has two sub types named {duplicate}");
        }
        IReadOnlySet<string> withBans = ReadBans(subTypesText);

        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
        string asymmetricText = ReadOptional(
            files, AsymmetricSubTypesFile(gameType), reportError, $"no asymmetric {gameType} sub types");
        if (asymmetricText is not null)
        {
            foreach (AsymmetricSubTypeConfig config in Deserialize<List<AsymmetricSubTypeConfig>>(asymmetricText) ?? [])
            {
                RegisterAsymmetricSubType(subTypes, descriptors, config, reportError);
            }
        }

        string matchmakingConfigText = ReadOptional(
            files, MatchmakingConfigFile(gameType), reportError, $"the default {gameType} matchmaking config");
        MatchmakingConfigBundle matchmakingConfig = matchmakingConfigText is null
            ? null
            : Deserialize<MatchmakingConfigBundle>(matchmakingConfigText);

        return new SubTypeSnapshot(gameType, subTypes, descriptors, withBans, matchmakingConfig);
    }

    // The text of a file the game type can do without, if it has one; reported if it is missing
    private static string ReadOptional(IConfigFiles files, string path, Action<string> reportError, string instead)
    {
        if (path is null)
        {
            return null;
        }

        string text = files.ReadText(path);
        if (text is null)
        {
            reportError($"{path} not found, using {instead}");
        }
        return text;
    }

    private static T Deserialize<T>(string text)
    {
        using JsonTextReader reader = new(new StringReader(text));
        return new JsonSerializer().Deserialize<T>(reader);
    }

    // GameSubType.Bans is not serialized, as the client does not have it, so the entries are read again for it
    private static IReadOnlySet<string> ReadBans(string subTypesText)
    {
        HashSet<string> withBans = [];
        foreach (JObject item in JArray.Parse(subTypesText))
        {
            JToken localizedNameToken = item["LocalizedName"];
            JToken bansToken = item["Bans"];

            if (localizedNameToken is { Type: JTokenType.String }
                && bansToken is { Type: JTokenType.Boolean }
                && (bool)bansToken)
            {
                withBans.Add(localizedNameToken.ToString());
            }
        }
        return withBans;
    }

    // Adds the asymmetric sub type to the sub types and descriptors being loaded, or reports why it cannot be. Internal
    // for SubTypeLoaderTest.
    internal static void RegisterAsymmetricSubType(
        List<GameSubType> subTypes,
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors,
        AsymmetricSubTypeConfig config,
        Action<string> reportError)
    {
        // Descriptors are found by name, and the sub types by the client: a nameless one would break both
        if (string.IsNullOrEmpty(config?.LocalizedName))
        {
            reportError("Cannot register an asymmetric subtype with no name "
                        + $"(base subtype '{config?.BaseSubTypeName}')");
            return;
        }

        // Its players' games, controlling one character, would be recorded as the base's fillers' are (the base sub
        // type, one actor), so the two would build each other's confidence (Elo.UpdateConfidence); with none, its
        // players would take no slot in a team
        if (config.NumControlledCharacters < 2)
        {
            reportError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                        + $"{config.NumControlledCharacters} controlled characters, "
                        + "it takes at least 2");
            return;
        }

        // Descriptors are found by name, so one named like a sub type before it would pass that sub type off as
        // asymmetric. GetConf follows a descriptor to its base: one named like its base would loop forever,
        // overflowing the stack, which can't be caught and takes the lobby down.
        if (subTypes.Any(st => st.LocalizedName == config.LocalizedName))
        {
            reportError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                        + "there already is a subtype with that name");
            return;
        }

        int baseIndex = subTypes.FindIndex(st => st.LocalizedName == config.BaseSubTypeName);
        if (baseIndex < 0)
        {
            reportError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                        + $"base subtype '{config.BaseSubTypeName}' not found");
            return;
        }

        // The game is started as the base, and the base's groups join the pool as fillers controlling one character
        // each: an asymmetric base would start it as an advertised sub type (ControlAllBots, no bots), and take its
        // players in as fillers.
        if (descriptors.ContainsKey(config.BaseSubTypeName))
        {
            reportError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                        + $"base subtype '{config.BaseSubTypeName}' is asymmetric");
            return;
        }

        // The advertised sub type has no bots, so its matchmaker fills each team with players, and the game, started
        // as the base, would add the base's bots on top of them
        GameSubType baseSubType = subTypes[baseIndex];
        if (baseSubType.TeamABots > 0 || baseSubType.TeamBBots > 0)
        {
            reportError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                        + $"base subtype '{config.BaseSubTypeName}' has bots");
            return;
        }

        // A player who fits in neither team would never be matched
        int teamSize = Math.Max(baseSubType.TeamAPlayers, baseSubType.TeamBPlayers);
        if (config.NumControlledCharacters > teamSize)
        {
            reportError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                        + $"{config.NumControlledCharacters} controlled characters, "
                        + $"a team of base subtype '{config.BaseSubTypeName}' has {teamSize}");
            return;
        }

        // FindAsymmetricDescriptor looks them up by base and number of characters, and so did the match history
        // for the matches saved before MatchEntry.SubType (MatchHistoryMongoDao.AsymmetricSubTypes)
        AsymmetricSubTypeDescriptor sameRole = descriptors.Values.FirstOrDefault(d =>
            d.BaseSubTypeIndex == baseIndex && d.NumControlledCharacters == config.NumControlledCharacters);
        if (sameRole is not null)
        {
            reportError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                        + $"{sameRole.LocalizedName} already has {config.NumControlledCharacters} "
                        + $"controlled characters on '{config.BaseSubTypeName}'");
            return;
        }

        // The first descriptor registered for a given base owns the active matchmaker pool.
        bool hasPrimary = descriptors.Values.Any(d => d.BaseSubTypeIndex == baseIndex && !d.SkipMatchmaking);

        var descriptor = new AsymmetricSubTypeDescriptor
        {
            LocalizedName = config.LocalizedName,
            BaseSubTypeName = config.BaseSubTypeName,
            NumControlledCharacters = config.NumControlledCharacters,
            BaseSubTypeIndex = baseIndex,
            SkipMatchmaking = hasPrimary,
            TurnTime = config.TurnTime,
            Requirements = config.Requirements,
        };
        GameSubType advertised = descriptor.CreateAdvertisedSubType(baseSubType);
        subTypes.Add(advertised);
        descriptor.SubTypeIndex = subTypes.Count - 1;
        descriptors[advertised.LocalizedName] = descriptor;
    }
}
