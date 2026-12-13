using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;
using static Tests.Lib.TestSubTypeFiles;

namespace Tests;

/// <summary>
/// Tests for <see cref="SubTypeCatalog"/> over a <see cref="FakeConfigFiles"/> with every file it must have
/// (<see cref="TestSubTypeFiles.Minimal"/>), which reports a change on the test's thread.
/// </summary>
public class SubTypeCatalogTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly FakeConfigFiles _files = Minimal();
    private readonly List<SubTypeChange> _changes = [];

    private SubTypeCatalog NewCatalog()
    {
        SubTypeCatalog catalog = new(_files);
        catalog.Changed += _changes.Add;
        return catalog;
    }

    private static string FirstName(SubTypeSnapshot snapshot) => snapshot.GetSubType(0).LocalizedName;

    [Fact]
    public void Get_LoadedAtStartup()
    {
        SubTypeCatalog catalog = NewCatalog();

        Assert.Equal("Deathmatch@Test", FirstName(catalog.Get(GameType.PvP)));
        Assert.Equal("Coop@Test", FirstName(catalog.Get(GameType.Coop)));
        Assert.Equal("Custom@Test", FirstName(catalog.Get(GameType.Custom)));
        Assert.Null(catalog.Get(GameType.Ranked));
    }

    [Fact]
    public void New_FileMissing_Throws()
    {
        _files.Delete(Custom);

        Assert.Throws<FileNotFoundException>(NewCatalog);
    }

    // Each of PvP's files rebuilds its snapshot, which is raised with the one it replaced
    [Theory]
    [InlineData(DeathMatch)]
    [InlineData(AsymmetricPvP)]
    [InlineData(PvPMatchmaking)]
    public void FileChanged_SnapshotReplaced(string file)
    {
        SubTypeCatalog catalog = NewCatalog();
        SubTypeSnapshot before = catalog.Get(GameType.PvP);

        _files.Write(file, file == DeathMatch
            ? SubTypes(SubType("Deathmatch@Test"), SubType("Added@Test"))
            : file == AsymmetricPvP
                ? Asymmetric(("Asymmetric2@Test", "Deathmatch@Test", 2))
                : """{ "subTypes": {} }""");

        SubTypeSnapshot after = catalog.Get(GameType.PvP);
        Assert.NotSame(before, after);
        Assert.Equal([new SubTypeChange(GameType.PvP, before, after)], _changes);
    }

    [Fact]
    public void FileChanged_NewSubTypesRead()
    {
        SubTypeCatalog catalog = NewCatalog();

        _files.Write(DeathMatch, SubTypes(SubType("Deathmatch@Test"), SubType("Added@Test", bans: true)));

        SubTypeSnapshot snapshot = catalog.Get(GameType.PvP);
        Assert.Equal(["Deathmatch@Test", "Added@Test"], snapshot.SubTypes.Select(st => st.LocalizedName));
        Assert.True(snapshot.HasBans("Added@Test"));
    }

    // A game type's files rebuild that game type only
    [Fact]
    public void OtherGameTypesFileChanged_NotRebuilt()
    {
        SubTypeCatalog catalog = NewCatalog();
        SubTypeSnapshot pvp = catalog.Get(GameType.PvP);
        SubTypeSnapshot coop = catalog.Get(GameType.Coop);

        _files.Write(Custom, SubTypes(SubType("Custom@Test"), SubType("Custom2@Test")));

        Assert.Same(pvp, catalog.Get(GameType.PvP));
        Assert.Same(coop, catalog.Get(GameType.Coop));
        Assert.Equal(GameType.Custom, Assert.Single(_changes).GameType);
    }

    // As when a file is saved half written
    [Fact]
    public void ReloadFails_KeepsTheLastGood()
    {
        SubTypeCatalog catalog = NewCatalog();
        SubTypeSnapshot before = catalog.Get(GameType.PvP);

        _files.Write(DeathMatch, "[{ \"LocalizedName\": ");
        _files.Delete(DeathMatch);

        Assert.Same(before, catalog.Get(GameType.PvP));
        Assert.Empty(_changes);
    }

    // Fixed again, it is read
    [Fact]
    public void ReloadFails_ThenFixed_Read()
    {
        SubTypeCatalog catalog = NewCatalog();

        _files.Write(DeathMatch, "[{ \"LocalizedName\": ");
        _files.Write(DeathMatch, SubTypes(SubType("Fixed@Test")));

        Assert.Equal("Fixed@Test", FirstName(catalog.Get(GameType.PvP)));
        Assert.Single(_changes);
    }

    [Fact]
    public void Changed_HandlerThrows_OtherHandlersStillCalled()
    {
        SubTypeCatalog catalog = new(_files);
        catalog.Changed += _ => throw new InvalidOperationException("handler failed");
        catalog.Changed += _changes.Add;

        _files.Write(Coop, SubTypes(SubType("Coop2@Test")));

        Assert.Single(_changes);
        Assert.Equal("Coop2@Test", FirstName(catalog.Get(GameType.Coop)));
    }

    // A handler that reads the catalog sees the new snapshot
    [Fact]
    public void Changed_HandlerReadsTheNewSnapshot()
    {
        SubTypeCatalog catalog = new(_files);
        List<string> seen = [];
        catalog.Changed += _ => seen.Add(FirstName(catalog.Get(GameType.Coop)));

        _files.Write(Coop, SubTypes(SubType("Coop2@Test")));

        Assert.Equal(["Coop2@Test"], seen);
    }

    [Fact]
    public void Dispose_StopsWatching()
    {
        SubTypeCatalog catalog = NewCatalog();
        Assert.Equal(5, _files.Watches);

        catalog.Dispose();
        _files.Write(Coop, SubTypes(SubType("Coop2@Test")));

        Assert.Equal(0, _files.Watches);
        Assert.Empty(_changes);
    }

    // A reload builds the descriptors anew; the first asymmetric sub type of a base keeps matching the base's pool. Each
    // one used to see its own copy from the previous load and step down, so the pool went round to the next one and, a
    // load in four, to none.
    [Theory]
    [InlineData("Deathmatch@SubTypes", "Asymmetric2Deathmatch@SubTypes")]
    [InlineData("RankedCustom@SubTypes", "Asymmetric2Draft@SubTypes")]
    public void Reload_FirstAsymmetricSubTypeKeepsMatchmaking(string baseSubType, string expectedOwner)
    {
        FakeConfigFiles files = Repository();
        SubTypeCatalog catalog = new(files);

        AssertOwner();
        for (int reload = 0; reload < 4; reload++)
        {
            files.Write(AsymmetricPvP, files.ReadText(AsymmetricPvP)!);
            AssertOwner();
        }

        void AssertOwner()
        {
            SubTypeSnapshot pvp = catalog.Get(GameType.PvP);
            List<string> owners = Enumerable.Range(2, 3)
                .Select(numControlledCharacters => pvp.FindAsymmetricDescriptor(baseSubType, numControlledCharacters))
                .Where(descriptor => descriptor is { SkipMatchmaking: false })
                .Select(descriptor => descriptor!.LocalizedName)
                .ToList();
            Assert.Equal(expectedOwner, Assert.Single(owners));
        }
    }

    // ---- ChangedBits ----

    // PvP's sub types before the change: A, B, C; with an asymmetric one of A for 2 characters after them, if asked
    private SubTypeChange ChangeOfPvP(string[] after, bool asymmetric = false)
    {
        _files.With(DeathMatch, SubTypes(SubType("A@Test"), SubType("B@Test"), SubType("C@Test")));
        if (asymmetric)
        {
            _files.With(AsymmetricPvP, Asymmetric(("Asymmetric2A@Test", "A@Test", 2)));
        }
        NewCatalog();

        _files.Write(DeathMatch, SubTypes(after.Select(name => SubType(name)).ToArray()));

        return Assert.Single(_changes);
    }

    [Theory]
    [InlineData(new[] { "A@Test", "B@Test", "C@Test", "D@Test" }, 0)] // appended
    [InlineData(new[] { "B@Test", "A@Test", "C@Test" }, 0b011)] // moved
    [InlineData(new[] { "A@Test", "C@Test" }, 0b110)] // removed: C moved, and nothing at its place
    [InlineData(new[] { "A@Test", "X@Test", "C@Test" }, 0b010)] // renamed
    [InlineData(new[] { "A@Test", "B@Test" }, 0b100)] // the last removed
    public void ChangedBits_SubTypesWhoseIndexMeansAnotherOne(string[] after, int expected)
    {
        Assert.Equal(expected, ChangeOfPvP(after).ChangedBits);
    }

    // The asymmetric sub types come after the file's: one more there moves them
    [Fact]
    public void ChangedBits_SubTypeAdded_AsymmetricOnesMoved()
    {
        Assert.Equal(0b1000, ChangeOfPvP(["A@Test", "B@Test", "C@Test", "D@Test"], asymmetric: true).ChangedBits);
    }

    // Contents are no index
    [Fact]
    public void ChangedBits_ContentsChanged_None()
    {
        _files.With(DeathMatch, SubTypes(SubType("A@Test")));
        NewCatalog();

        _files.Write(DeathMatch, SubTypes(SubType("A@Test", bans: true, teamPlayers: 2)));

        Assert.Equal(0, Assert.Single(_changes).ChangedBits);
    }
}
