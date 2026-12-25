using CentralServer.LobbyServer.Gamemode;
using Newtonsoft.Json.Linq;

namespace Tests.Lib;

/// <summary>
/// The config files the sub type catalog loads (<c>SubTypeLoader</c>), as a test writes them into a
/// <see cref="FakeConfigFiles"/>: their paths, and their JSON built from a few fields.
/// </summary>
public static class TestSubTypeFiles
{
    public const string DeathMatch = "GameSubTypes/DeathMatch.json";
    public const string AsymmetricPvP = "GameSubTypes/AsymmetricPvP.json";
    public const string PvPMatchmaking = "Matchmaking/PvP.json";
    public const string Coop = "GameSubTypes/Coop.json";
    public const string Custom = "GameSubTypes/Custom.json";

    /// <summary>
    /// An entry of a sub types file: teams of <paramref name="teamPlayers"/>, no mods, only <paramref name="map"/>.
    /// </summary>
    public static JObject SubType(
        string name,
        bool? bans = null,
        int teamPlayers = 4,
        int teamBots = 0,
        int? teamBBots = null,
        string? map = null)
    {
        JObject entry = new()
        {
            ["LocalizedName"] = name,
            ["TeamAPlayers"] = teamPlayers,
            ["TeamBPlayers"] = teamPlayers,
            ["TeamABots"] = teamBots,
            ["TeamBBots"] = teamBBots ?? teamBots,
            ["GameMapConfigs"] = map is null
                ? new JArray()
                : new JArray(new JObject { ["Map"] = map, ["IsActive"] = true }),
            ["Mods"] = new JArray(),
            ["GameOverrides"] = new JObject(),
        };
        if (bans is not null)
        {
            entry["Bans"] = bans.Value;
        }
        return entry;
    }

    public static string SubTypes(params JObject[] entries) => new JArray(entries.Cast<object>().ToArray()).ToString();

    /// <summary>An asymmetric sub types file.</summary>
    public static string Asymmetric(params (string Name, string BaseName, int Characters)[] entries)
    {
        return new JArray(entries
                .Select(entry => new JObject
                {
                    ["LocalizedName"] = entry.Name,
                    ["BaseSubTypeName"] = entry.BaseName,
                    ["NumControlledCharacters"] = entry.Characters,
                })
                .Cast<object>()
                .ToArray())
            .ToString();
    }

    /// <summary>
    /// In-memory copies of the repository's files (Config, which the build copies next to the tests), for a test to
    /// change without touching the others'.
    /// </summary>
    public static FakeConfigFiles Repository()
    {
        FakeConfigFiles files = new();
        foreach (string file in SubTypeLoader.GameTypes.SelectMany(SubTypeLoader.FilesOf))
        {
            string path = Path.Combine("Config", file);
            if (File.Exists(path))
            {
                files.With(file, File.ReadAllText(path));
            }
        }
        return files;
    }

    /// <summary>A catalog of the repository's sub types, over copies of its files (<see cref="Repository"/>).</summary>
    public static SubTypeCatalog Catalog() => new(Repository());

    /// <summary>
    /// Every file the catalog must have, with one sub type each (<c>Deathmatch@Test</c>, <c>Coop@Test</c>,
    /// <c>Custom@Test</c>); no asymmetric sub types, no matchmaking config.
    /// </summary>
    public static FakeConfigFiles Minimal()
    {
        return new FakeConfigFiles()
            .With(DeathMatch, SubTypes(SubType("Deathmatch@Test")))
            .With(Coop, SubTypes(SubType("Coop@Test")))
            .With(Custom, SubTypes(SubType("Custom@Test")));
    }
}
