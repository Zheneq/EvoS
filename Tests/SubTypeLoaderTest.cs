using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;
using static Tests.Lib.TestSubTypeFiles;

namespace Tests;

/// <summary>
/// Tests for <see cref="SubTypeLoader.Load"/> over a <see cref="FakeConfigFiles"/> written by each test, and once over
/// the repository's config (Config, which the build copies next to the tests). The asymmetric sub types' checks are
/// <c>MatchmakingQueueTest</c>'s.
/// </summary>
public class SubTypeLoaderTest(ITestOutputHelper output) : EvosTest(output)
{
    private const string Base = "Base@Test";
    private const string Other = "Other@Test";
    private const string Asymmetric2 = "Asymmetric2Base@Test";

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
            .With(AsymmetricPvP, Asymmetric((Asymmetric2, Base, 2)));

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

    // Coop has no asymmetric sub types or matchmaking config files, and PvP need not have them
    [Theory]
    [InlineData(GameType.PvP, DeathMatch)]
    [InlineData(GameType.Coop, Coop)]
    public void Load_OnlyTheSubTypesFile_NoAsymmetricSubTypesDefaultConfig(GameType gameType, string subTypesFile)
    {
        FakeConfigFiles files = new FakeConfigFiles().With(subTypesFile, SubTypes(SubType(Base)));

        SubTypeSnapshot snapshot = Load(files, gameType);

        Assert.Equal([Base], Names(snapshot));
        Assert.Empty(snapshot.AsymmetricDescriptors);
        Assert.Equal(TimeSpan.FromMinutes(10), snapshot.GetConf(Base).FallbackTime);
    }

    // The others are registered
    [Fact]
    public void Load_AsymmetricSubTypeThatCannotBeRegistered_LeftOutAndReported()
    {
        FakeConfigFiles files = new FakeConfigFiles()
            .With(DeathMatch, SubTypes(SubType(Base)))
            .With(AsymmetricPvP, Asymmetric(("Orphan@Test", "Missing@Test", 2), (Asymmetric2, Base, 2)));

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

    // A copy to change, as a game is given
    [Fact]
    public void CloneSubTypes_Copies()
    {
        SubTypeSnapshot snapshot = Load(new FakeConfigFiles().With(DeathMatch, SubTypes(SubType(Base))));

        List<GameSubType> copies = snapshot.CloneSubTypes();
        copies[0].LocalizedName = Other;

        Assert.Equal([Base], Names(snapshot));
    }
}
