using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.NetworkMessages;
using Tests.Lib;
using Xunit;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="SessionManagerClientNotifier"/>.
/// </summary>
public class ClientNotifierTest(ITestOutputHelper output) : EvosTest(output)
{
    [Fact]
    public void DefaultNotifierNoOpsForOfflineAccounts()
    {
        // A new account has no session; the production notifier must not throw.
        long offline = TestIds.Next();
        var message = new MatchmakingQueueAssignmentNotification { MatchmakingQueueInfo = null };
        LocalizationPayload sysMsg = LocalizationPayload.Create("GroupDisbanded", "Global");
        var notifier = new SessionManagerClientNotifier(new TestLobby().Sessions);

        var ex = Record.Exception(() =>
        {
            notifier.Send(offline, message);
            notifier.SendSystemMessage(offline, sysMsg);
            notifier.MarkFriendListForUpdate(offline);
            notifier.BroadcastRefreshGroup(offline, true);
            notifier.RefreshGroup(offline);
        });

        Assert.Null(ex);
    }
}
