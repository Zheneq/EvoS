using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.Network.NetworkMessages;
using Tests.Lib;
using Xunit.Abstractions;
using static Tests.Lib.TestSubTypeFiles;

namespace Tests;

/// <summary>
/// Tests for <see cref="QueueStatusUpdates"/>: a catalog over <see cref="FakeConfigFiles"/>, which reports a change on
/// the test's thread, a <see cref="FakeSessionRegistry"/> for the online players and a block manager of its own.
/// </summary>
public class QueueStatusUpdatesTest : EvosTest
{
    private const long A = 1;
    private const long B = 2;

    private readonly FakeConfigFiles _files = Minimal();
    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly GameTypeAvailabilityManager _availability;

    public QueueStatusUpdatesTest(ITestOutputHelper output) : base(output)
    {
        SubTypeCatalog subTypes = new(_files);
        _availability = new GameTypeAvailabilityManager(_notifier, subTypes);
        _ = new QueueStatusUpdates(subTypes, _sessions, _availability, _notifier);
    }

    private List<ServerQueueConfigurationUpdateNotification> StatusesSentTo(long accountId) => _notifier.Sent
        .Where(sent => sent.AccountId == accountId)
        .Select(sent => sent.Message)
        .OfType<ServerQueueConfigurationUpdateNotification>()
        .ToList();

    // With the new sub types, so that the client shows them
    [Fact]
    public void SubTypesChanged_EveryOnlinePlayerGetsTheQueueStatus()
    {
        _sessions.StartSession(A);
        _sessions.StartSession(B);

        _files.Write(Custom, SubTypes(SubType("Custom@Test"), SubType("Added@Test")));

        foreach (long accountId in new[] { A, B })
        {
            ServerQueueConfigurationUpdateNotification status = Assert.Single(StatusesSentTo(accountId));
            Assert.Equal(
                ["Custom@Test", "Added@Test"],
                status.GameTypeAvailabilies[GameType.Custom].SubTypes.Select(subType => subType.LocalizedName));
        }
    }

    // Built for each player: one blocked from games sees every game type inactive
    [Fact]
    public void SubTypesChanged_PlayerBlockedFromGames_EveryGameTypeInactive()
    {
        _sessions.StartSession(A);
        _sessions.StartSession(B);
        _notifier.OnlineAccounts.Add(A);
        _availability.Block(A, "test", "testing", DisableFlags.Games);
        _notifier.ClearRecorded();

        _files.Write(Coop, SubTypes(SubType("Coop2@Test")));

        Assert.All(Assert.Single(StatusesSentTo(A)).GameTypeAvailabilies.Values,
            availability => Assert.False(availability.IsActive));
        Assert.Contains(Assert.Single(StatusesSentTo(B)).GameTypeAvailabilies.Values, availability => availability.IsActive);
    }

    [Fact]
    public void SubTypesChanged_NobodyOnline_NothingSent()
    {
        _files.Write(Coop, SubTypes(SubType("Coop2@Test")));

        Assert.Empty(_notifier.Sent);
    }
}
