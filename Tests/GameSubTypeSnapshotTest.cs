using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit.Abstractions;
using static Tests.Lib.TestSubTypeFiles;

namespace Tests;

/// <summary>
/// Tests for what a PvP game takes from the sub types its match was made with (<see cref="Game.SubTypeSnapshot"/>):
/// the draft's bans. A catalog over <see cref="FakeConfigFiles"/>, with sub type names of each test's own: the catalog
/// also keeps the bans of every sub type it loads where a custom game's draft reads them.
/// </summary>
public class GameSubTypeSnapshotTest(ITestOutputHelper output) : EvosTest(output)
{
    private readonly string _draft = $"Draft{Guid.NewGuid():N}@Test";

    // As the queue or a match event starts it
    private sealed class StartedGame : PvpGame
    {
        public StartedGame(SubTypeSnapshot subTypes, string subType) : base(null)
        {
            SubTypeSnapshot = subTypes;
            GameSubType = subTypes.SubTypes.Single(st => st.LocalizedName == subType).Clone();
        }
    }

    // Its own snapshot's, however the catalog has changed since its match was made
    [Fact]
    public void HasBans_FromItsSnapshot()
    {
        FakeConfigFiles files = Minimal().With(DeathMatch, SubTypes(SubType(_draft, bans: true)));
        SubTypeCatalog catalog = new(files);
        IDraftHost game = new StartedGame(catalog.Get(GameType.PvP), _draft);

        files.Write(DeathMatch, SubTypes(SubType(_draft, bans: false)));

        Assert.True(game.HasBans);
        Assert.False(((IDraftHost)new StartedGame(catalog.Get(GameType.PvP), _draft)).HasBans);
    }
}
