using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.NetworkMessages;
using Tests.Lib;
using Xunit;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for the transitional static access point <see cref="ClientNotifier"/>.
/// Joined to [Collection("ClientNotifierSeam")] because it replaces the process-global client notifier.
/// </summary>
[Collection("ClientNotifierSeam")]
public class ClientNotifierTest(ITestOutputHelper output) : EvosTest(output)
{
    private const long AccountId = 1_200_001;

    [Fact]
    public void AmbientForwardsToScopedNotifierAndBackToDefault()
    {
        // Captured before the scope exists, as by a shared instance built once
        IClientNotifier ambient = new TestLobby().Notifier;
        var message = new MatchmakingQueueAssignmentNotification { MatchmakingQueueInfo = null };
        RecordingClientNotifier recorder;

        using (var scope = new ClientNotifierScope())
        {
            recorder = scope.Notifier;
            recorder.OnlineAccounts.Add(AccountId);

            Assert.True(ambient.IsOnline(AccountId));
            ambient.Send(AccountId, message);

            var (accountId, sent) = Assert.Single(recorder.Sent);
            Assert.Equal(AccountId, accountId);
            Assert.Same(message, sent);
        }

        Assert.IsType<SessionManagerClientNotifier>(ClientNotifier.Get());
        ambient.Send(AccountId, message);
        Assert.Single(recorder.Sent);
    }
}
