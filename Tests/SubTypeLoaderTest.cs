using System.Reflection;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Network.Static;
using Newtonsoft.Json.Linq;
using Tests.Lib;
using Xunit.Abstractions;
using static Tests.Lib.TestSubTypeFiles;

namespace Tests;

/// <summary>
/// Tests for <see cref="SubTypeLoader.Load"/> over a <see cref="FakeConfigFiles"/> written by each test, and once over
/// the repository's config (Config, which the build copies next to the tests), and for the asymmetric sub types' checks
/// (<see cref="SubTypeLoader.RegisterAsymmetricSubType"/>) and descriptors.
/// </summary>
public class SubTypeLoaderTest(ITestOutputHelper output) : EvosTest(output)
{
    private const string Base = "Base@Test";
    private const string Other = "Other@Test";
    private const string Asymmetric2 = "Asymmetric2Base@Test";

    // A matchmaking config file with no sub types' config, for a test about something else to have one
    private const string NoConfig = """{ "subTypes": {} }""";

    private readonly List<string> _errors = [];

    private SubTypeSnapshot Load(FakeConfigFiles files, GameType gameType = GameType.PvP) =>
        SubTypeLoader.Load(files, gameType, _errors.Add);

    private static List<string> Names(SubTypeSnapshot snapshot) =>
        snapshot.SubTypes.Select(subType => subType.LocalizedName).ToList();

    [Fact]
    public void Load_SubTypesInTheFilesOrderThenTheAsymmetricOnes()
    {
        FakeConfigFiles files = new FakeConfigFiles()
            .With(DeathMatch, SubTypes(SubType(Base), SubType(Other)))
            .With(AsymmetricPvP, Asymmetric((Asymmetric2, Base, 2)))
            .With(PvPMatchmaking, NoConfig);

        SubTypeSnapshot snapshot = Load(files);

        Assert.Equal(GameType.PvP, snapshot.GameType);
        Assert.Equal([Base, Other, Asymmetric2], Names(snapshot));
        Assert.True(snapshot.IsAsymmetric(Asymmetric2));
        Assert.False(snapshot.IsAsymmetric(Base));
        AsymmetricSubTypeDescriptor descriptor = snapshot.FindAsymmetricDescriptor(Base, 2)!;
        Assert.Equal((0, 2), (descriptor.BaseSubTypeIndex, descriptor.SubTypeIndex));
        Assert.Empty(_errors);
    }

    // The client is not sent Bans, so GameSubType does not take it from the file
    [Fact]
    public void Load_BansFromTheEntries()
    {
        FakeConfigFiles files = new FakeConfigFiles()
            .With(DeathMatch, SubTypes(SubType(Base, bans: true), SubType(Other, bans: false), SubType("Plain@Test")))
            .With(AsymmetricPvP, Asymmetric((Asymmetric2, Base, 2)));

        SubTypeSnapshot snapshot = Load(files);

        Assert.True(snapshot.HasBans(Base));
        Assert.False(snapshot.HasBans(Other));
        Assert.False(snapshot.HasBans("Plain@Test"));
        Assert.False(snapshot.HasBans(Asymmetric2));
        Assert.False(snapshot.HasBans("Unknown@Test"));
    }

    // An asymmetric sub type's matchmaking config is its base's
    [Fact]
    public void Load_MatchmakingConfig()
    {
        FakeConfigFiles files = new FakeConfigFiles()
            .With(DeathMatch, SubTypes(SubType(Base), SubType(Other)))
            .With(AsymmetricPvP, Asymmetric((Asymmetric2, Base, 2)))
            .With(PvPMatchmaking, $$"""{ "subTypes": { "{{Base}}": { "FallbackTime": "00:01:00" } } }""");

        SubTypeSnapshot snapshot = Load(files);

        Assert.Equal(TimeSpan.FromMinutes(1), snapshot.GetConf(Base).FallbackTime);
        Assert.Equal(TimeSpan.FromMinutes(1), snapshot.GetConf(Asymmetric2).FallbackTime);
        Assert.Equal(TimeSpan.FromMinutes(10), snapshot.GetConf(Other).FallbackTime);
    }

    // PvP can do without its asymmetric sub types and matchmaking config files, which are reported missing
    [Fact]
    public void Load_OptionalFilesMissing_ReportedNoAsymmetricSubTypesDefaultConfig()
    {
        FakeConfigFiles files = new FakeConfigFiles().With(DeathMatch, SubTypes(SubType(Base)));

        SubTypeSnapshot snapshot = Load(files);

        Assert.Equal([Base], Names(snapshot));
        Assert.Empty(snapshot.AsymmetricDescriptors);
        Assert.Equal(TimeSpan.FromMinutes(10), snapshot.GetConf(Base).FallbackTime);
        Assert.Equal(
            [
                $"{AsymmetricPvP} not found, using no asymmetric PvP sub types",
                $"{PvPMatchmaking} not found, using the default PvP matchmaking config",
            ],
            _errors);
    }

    // Coop has neither file: nothing is missing
    [Fact]
    public void Load_GameTypeWithOnlyASubTypesFile_NothingReported()
    {
        FakeConfigFiles files = new FakeConfigFiles().With(Coop, SubTypes(SubType(Base)));

        SubTypeSnapshot snapshot = Load(files, GameType.Coop);

        Assert.Equal([Base], Names(snapshot));
        Assert.Empty(snapshot.AsymmetricDescriptors);
        Assert.Equal(TimeSpan.FromMinutes(10), snapshot.GetConf(Base).FallbackTime);
        Assert.Empty(_errors);
    }

    // The others are registered
    [Fact]
    public void Load_AsymmetricSubTypeThatCannotBeRegistered_LeftOutAndReported()
    {
        FakeConfigFiles files = new FakeConfigFiles()
            .With(DeathMatch, SubTypes(SubType(Base)))
            .With(AsymmetricPvP, Asymmetric(("Orphan@Test", "Missing@Test", 2), (Asymmetric2, Base, 2)))
            .With(PvPMatchmaking, NoConfig);

        SubTypeSnapshot snapshot = Load(files);

        Assert.Equal([Base, Asymmetric2], Names(snapshot));
        Assert.Contains("base subtype 'Missing@Test' not found", Assert.Single(_errors));
    }

    [Fact]
    public void Load_NoSubTypesFile_Throws()
    {
        FakeConfigFiles files = new FakeConfigFiles().With(AsymmetricPvP, Asymmetric());

        Assert.Throws<FileNotFoundException>(() => Load(files));
    }

    // As when a file is being edited
    [Theory]
    [InlineData(DeathMatch)]
    [InlineData(AsymmetricPvP)]
    [InlineData(PvPMatchmaking)]
    public void Load_FileThatDoesNotParse_Throws(string brokenFile)
    {
        FakeConfigFiles files = new FakeConfigFiles()
            .With(DeathMatch, SubTypes(SubType(Base)))
            .With(AsymmetricPvP, Asymmetric((Asymmetric2, Base, 2)))
            .With(PvPMatchmaking, """{ "subTypes": {} }""")
            .With(brokenFile, "[{ \"LocalizedName\": ");

        Assert.ThrowsAny<Exception>(() => Load(files));
    }

    [Fact]
    public void Load_FileThatCannotBeRead_Throws()
    {
        FakeConfigFiles files = new FakeConfigFiles().With(DeathMatch, SubTypes(SubType(Base)));
        files.ReadFailures[AsymmetricPvP] = new IOException("in use");

        Assert.Throws<IOException>(() => Load(files));
    }

    // The repository's config loads without errors, with asymmetric sub types for PvP
    [Fact]
    public void Load_RepositoryConfig()
    {
        using ConfigFiles files = new();

        foreach (GameType gameType in SubTypeLoader.GameTypes)
        {
            SubTypeSnapshot snapshot = SubTypeLoader.Load(files, gameType, _errors.Add);
            Assert.NotEmpty(snapshot.SubTypes);
        }

        Assert.NotEmpty(SubTypeLoader.Load(files, GameType.PvP, _errors.Add).AsymmetricDescriptors);
        Assert.Empty(_errors);
    }

    // A copy to change, as a game is given: a game sets its turn time (Game.BuildGameInfo)
    [Fact]
    public void CloneSubTypes_Copies()
    {
        JObject entry = SubType(Base);
        entry["GameOverrides"] = new JObject { ["TurnTimeSpan"] = "00:00:20" };
        SubTypeSnapshot snapshot = Load(new FakeConfigFiles().With(DeathMatch, SubTypes(entry)));

        List<GameSubType> copies = snapshot.CloneSubTypes();
        copies[0].LocalizedName = Other;
        copies[0].GameOverrides.TurnTimeSpan = TimeSpan.FromSeconds(30);

        Assert.Equal([Base], Names(snapshot));
        Assert.Equal(TimeSpan.FromSeconds(20), snapshot.GetSubType(0).GameOverrides.TurnTimeSpan);
    }

    // None of its lists and objects are the original's
    [Fact]
    public void Clone_SharesNothingThatCanChange()
    {
        GameSubType original = new()
        {
            GameMapConfigs = [new GameMapConfig("map")],
            Mods = [GameSubType.SubTypeMods.Exclusive],
            Requirements = RequirementCollection.Create(),
            TeamComposition = new TeamCompositionRules { Rules = [] },
            GameOverrides = new GameValueOverrides(),
            RankedSelectionOrder = [GameSubType.RankedSelectionOrderType.Random],
        };

        GameSubType copy = original.Clone();

        FieldInfo[] references = typeof(GameSubType).GetFields(BindingFlags.Instance | BindingFlags.Public)
            .Where(field => !field.FieldType.IsValueType && field.FieldType != typeof(string))
            .ToArray();
        Assert.All(references, field =>
        {
            Assert.True(field.GetValue(original) is not null, $"{field.Name} is not set by the test");
            Assert.NotSame(field.GetValue(original), field.GetValue(copy));
        });
        Assert.Equal(original.Mods, copy.Mods);
        Assert.Equal(original.RankedSelectionOrder, copy.RankedSelectionOrder);
        Assert.NotSame(original.TeamComposition.Rules, copy.TeamComposition.Rules);
    }

    [Fact]
    public void Load_TwoSubTypesOfOneName_Throws()
    {
        FakeConfigFiles files = new FakeConfigFiles().With(DeathMatch, SubTypes(SubType(Base), SubType(Base)));

        Assert.Throws<InvalidDataException>(() => Load(files));
    }

    // A list in the file is the list, not more items after the defaults
    [Fact]
    public void Load_MatchmakingConfigLists_ReplaceTheDefaults()
    {
        FakeConfigFiles files = new FakeConfigFiles()
            .With(DeathMatch, SubTypes(SubType(Base)))
            .With(AsymmetricPvP, Asymmetric())
            .With(PvPMatchmaking, $$"""
                { "subTypes": { "{{Base}}": {
                    "EloConfidenceFactor": [1, 0.8, 0.6],
                    "EloConfidenceRetention": ["10.00:00:00"],
                    "EloConfidenceUpgrade": [5, 15]
                } } }
                """);

        MatchmakingConfiguration conf = Load(files).GetConf(Base);

        Assert.Equal([1f, 0.8f, 0.6f], conf.EloConfidenceFactor);
        Assert.Equal([TimeSpan.FromDays(10)], conf.EloConfidenceRetention);
        Assert.Equal([5, 15], conf.EloConfidenceUpgrade);
    }

    [Fact]
    public void GetConf_AsymmetricSubTypeWithItsOwn_UsesItsOwn()
    {
        FakeConfigFiles files = new FakeConfigFiles()
            .With(DeathMatch, SubTypes(SubType(Base)))
            .With(AsymmetricPvP, Asymmetric((Asymmetric2, Base, 2)))
            .With(PvPMatchmaking, $$"""
                { "subTypes": {
                    "{{Base}}": { "FallbackTime": "00:01:00" },
                    "{{Asymmetric2}}": { "FallbackTime": "00:02:00" }
                } }
                """);

        Assert.Equal(TimeSpan.FromMinutes(2), Load(files).GetConf(Asymmetric2).FallbackTime);
    }

    // ---- RegisterAsymmetricSubType, on the repository's PvP sub types ----

    private const string Deathmatch = "Deathmatch@SubTypes";
    private const string Asymmetric2Deathmatch = "Asymmetric2Deathmatch@SubTypes";
    private const string RankedCustom = "RankedCustom@SubTypes";
    private const string AllFourCharacters = "AllFourCharacters@SubTypes"; // has bots
    private const string TestAsymmetric = "TestAsymmetric@SubTypes"; // in no config

    // With the asymmetric sub types registered from the file; the descriptors a test registers to start from none
    private static List<GameSubType> RepositoryPvP() =>
        SubTypeLoader.Load(Repository(), GameType.PvP, _ => { }).SubTypes.ToList();

    private void Register(
        List<GameSubType> subTypes,
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors,
        AsymmetricSubTypeConfig? config)
    {
        SubTypeLoader.RegisterAsymmetricSubType(subTypes, descriptors, config!, _errors.Add);
    }

    // Named like its base, GetConf would follow it to itself forever; named like another sub type, it would pass
    // that one off as asymmetric
    [Theory]
    [InlineData(Deathmatch, Deathmatch)]
    [InlineData(Asymmetric2Deathmatch, RankedCustom)]
    public void RegisterAsymmetricSubType_NameTaken_LeftOutAndReported(string name, string baseSubType)
    {
        List<GameSubType> subTypes = RepositoryPvP();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
        int count = subTypes.Count;

        Register(subTypes, descriptors, new AsymmetricSubTypeConfig
        {
            LocalizedName = name,
            BaseSubTypeName = baseSubType,
            NumControlledCharacters = 2,
        });

        Assert.Equal(count, subTypes.Count);
        Assert.Empty(descriptors);
        Assert.Contains($"Cannot register asymmetric subtype {name}", Assert.Single(_errors));
    }

    // After an asymmetric sub type of Deathmatch for 2 characters: one based on it would start its games as an
    // asymmetric sub type, and another for Deathmatch and 2 characters could not be told apart from it. The first one
    // stays.
    [Theory]
    [InlineData(TestAsymmetric, 3)]
    [InlineData(Deathmatch, 2)]
    public void RegisterAsymmetricSubType_ClashesWithAsymmetricSubType_LeftOutAndReported(
        string baseSubType,
        int numControlledCharacters)
    {
        const string name = "TestAsymmetricClash@SubTypes";
        List<GameSubType> subTypes = RepositoryPvP();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
        Register(subTypes, descriptors, new AsymmetricSubTypeConfig
        {
            LocalizedName = TestAsymmetric,
            BaseSubTypeName = Deathmatch,
            NumControlledCharacters = 2,
        });
        int count = subTypes.Count;

        Register(subTypes, descriptors, new AsymmetricSubTypeConfig
        {
            LocalizedName = name,
            BaseSubTypeName = baseSubType,
            NumControlledCharacters = numControlledCharacters,
        });

        Assert.Equal(count, subTypes.Count);
        Assert.Equal(TestAsymmetric, Assert.Single(descriptors).Key);
        Assert.Contains($"Cannot register asymmetric subtype {name}", Assert.Single(_errors));
    }

    // One character would be recorded like a base filler's games, none would take no slot, and five fit in no team
    // of Deathmatch (4). PvP's AllFourCharacters has bots, which the game would add on top of the players.
    [Theory]
    [InlineData(Deathmatch, 1)]
    [InlineData(Deathmatch, 0)]
    [InlineData(Deathmatch, -1)]
    [InlineData(Deathmatch, 5)]
    [InlineData(AllFourCharacters, 2)]
    public void RegisterAsymmetricSubType_Misconfigured_LeftOutAndReported(
        string baseSubType,
        int numControlledCharacters)
    {
        List<GameSubType> subTypes = RepositoryPvP();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
        int count = subTypes.Count;

        Register(subTypes, descriptors, new AsymmetricSubTypeConfig
        {
            LocalizedName = TestAsymmetric,
            BaseSubTypeName = baseSubType,
            NumControlledCharacters = numControlledCharacters,
        });

        Assert.Equal(count, subTypes.Count);
        Assert.Empty(descriptors);
        Assert.Contains($"Cannot register asymmetric subtype {TestAsymmetric}", Assert.Single(_errors));
    }

    // A player controlling a whole team fits
    [Fact]
    public void RegisterAsymmetricSubType_AsManyCharactersAsATeam_Registered()
    {
        List<GameSubType> subTypes = RepositoryPvP();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();

        Register(subTypes, descriptors, new AsymmetricSubTypeConfig
        {
            LocalizedName = TestAsymmetric,
            BaseSubTypeName = Deathmatch,
            NumControlledCharacters = 4,
        });

        Assert.Equal(TestAsymmetric, Assert.Single(descriptors).Key);
        Assert.Equal(TestAsymmetric, subTypes[^1].LocalizedName);
        Assert.Empty(_errors);
    }

    // An entry with no name, or a null one in the file, is left out, not thrown on: that would fail the whole load
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RegisterAsymmetricSubType_NoName_LeftOutAndReported(string? name)
    {
        List<GameSubType> subTypes = RepositoryPvP();
        Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
        int count = subTypes.Count;

        Register(subTypes, descriptors, new AsymmetricSubTypeConfig
        {
            LocalizedName = name,
            BaseSubTypeName = Deathmatch,
            NumControlledCharacters = 2,
        });
        Register(subTypes, descriptors, null);

        Assert.Equal(count, subTypes.Count);
        Assert.Empty(descriptors);
        Assert.Equal(2, _errors.Count(error => error.Contains("Cannot register an asymmetric subtype")));
    }

    // ---- FindAsymmetricDescriptor, on the repository's sub types ----

    private static SubTypeSnapshot RepositorySnapshot(GameType gameType) =>
        SubTypeLoader.Load(Repository(), gameType, _ => { });

    [Fact]
    public void FindAsymmetricDescriptor_ByBaseAndCharacterCount()
    {
        SubTypeSnapshot pvp = RepositorySnapshot(GameType.PvP);

        AsymmetricSubTypeDescriptor? descriptor = pvp.FindAsymmetricDescriptor(Deathmatch, 2);

        Assert.NotNull(descriptor);
        Assert.Equal(Asymmetric2Deathmatch, descriptor.LocalizedName);
        Assert.Equal(Asymmetric2Deathmatch, pvp.GetSubType(descriptor.SubTypeIndex).LocalizedName);
        Assert.Equal(Deathmatch, pvp.GetSubType(descriptor.BaseSubTypeIndex).LocalizedName);
    }

    [Theory]
    [InlineData(Deathmatch, 1)] // the base sub type itself is not asymmetric
    [InlineData(Deathmatch, 5)]
    [InlineData(Asymmetric2Deathmatch, 2)]
    public void FindAsymmetricDescriptor_NoSuchSubType_Null(string baseSubType, int numControlledCharacters)
    {
        Assert.Null(RepositorySnapshot(GameType.PvP).FindAsymmetricDescriptor(baseSubType, numControlledCharacters));
    }

    [Fact]
    public void FindAsymmetricDescriptor_OtherGameType_Null()
    {
        Assert.Null(RepositorySnapshot(GameType.Coop).FindAsymmetricDescriptor(Deathmatch, 2));
    }
}
