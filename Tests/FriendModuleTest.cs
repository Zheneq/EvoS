using System;
using System.Collections.Generic;
using CentralServer.LobbyServer.Friend;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Tests.Lib;
using Xunit;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="FriendModule"/> handlers.
/// </summary>
public class FriendModuleTest : EvosTest
{
    private readonly TestLobby _lobby = new();

    public FriendModuleTest(ITestOutputHelper output) : base(output)
    {
    }

    private (FriendModule module, RecordingClientConnection conn, CapturingRegistry registry)
        MakeModule(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var module = _lobby.FriendModule(conn);
        var registry = new CapturingRegistry();
        module.Register(registry);
        return (module, conn, registry);
    }

    private static PersistedAccountData MakeAccount(long accountId)
    {
        var account = new PersistedAccountData
        {
            AccountId = accountId,
            Handle = $"TestFriend#{accountId}",
            UserName = $"TestFriend{accountId}",
            AccountComponent = new AccountComponent(),
            SocialComponent = new SocialComponent(),
        };
        DB.Get().AccountDao.CreateAccount(account);
        return account;
    }

    // Helper: assert LocalizationPayload fields.
    private static void AssertLocalization(LocalizationPayload payload, string expectedTerm, string expectedContext)
    {
        Assert.NotNull(payload);
        Assert.Equal(expectedTerm, payload.Term);
        Assert.Equal(expectedContext, payload.Context);
    }

    // Case 1: FriendUpdateRequest with unknown FriendHandle and FriendAccountId = 0 →
    // one FriendUpdateResponse with localized PlayerNotFound error (Add path).
    [Fact]
    public void FriendUpdate_UnknownHandle_PlayerNotFoundError()
    {
        using var scope = new ClientNotifierScope(_lobby);

        long accountId = TestIds.Next();
        MakeAccount(accountId);
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new FriendUpdateRequest
        {
            FriendHandle = "NoSuchPlayer#9999",
            FriendAccountId = 0,
            FriendOperation = FriendOperation.Add,
            RequestId = 1
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<FriendUpdateResponse>(conn.Sent[0]);
        // The outer localization wraps a PlayerNotFound inner payload
        Assert.NotNull(response.LocalizedFailure);
        // For Add op GetFailTerm returns "FailedFriendAdd", context "FriendList"
        AssertLocalization(response.LocalizedFailure, "FailedFriendAdd", "FriendList");
    }

    // Case 2: FriendOperation.Add from AccountA targeting AccountB (no prior relationship) →
    // FriendUpdateResponse success (no LocalizedFailure). The RefreshFriendList notifications
    // go to both parties via ClientNotifier — we do not assert on the recording connection's
    // FriendListRefreshes count since AddFriendRequest goes through the notifier, not the
    // module's direct connection.
    [Fact]
    public void FriendUpdate_Add_NoPriorRelationship_SuccessResponse()
    {
        using var scope = new ClientNotifierScope(_lobby);

        long accountIdA = TestIds.Next();
        long accountIdB = TestIds.Next();
        MakeAccount(accountIdA);
        MakeAccount(accountIdB);
        _lobby.Groups.CreateGroup(accountIdA);
        _lobby.Groups.CreateGroup(accountIdB);
        var (_, conn, registry) = MakeModule(accountIdA);

        registry.Dispatch(new FriendUpdateRequest
        {
            FriendHandle = $"TestFriend#{accountIdB}",
            FriendAccountId = accountIdB,
            FriendOperation = FriendOperation.Add,
            RequestId = 2
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<FriendUpdateResponse>(conn.Sent[0]);
        Assert.Null(response.LocalizedFailure);
    }

    // Case 3: FriendOperation.Remove when AccountA and AccountB are not friends →
    // FriendUpdateResponse with NotFriendsWithPlayer localized failure.
    [Fact]
    public void FriendUpdate_Remove_NotFriends_NotFriendsWithPlayerError()
    {
        using var scope = new ClientNotifierScope(_lobby);

        long accountIdA = TestIds.Next();
        long accountIdB = TestIds.Next();
        MakeAccount(accountIdA);
        MakeAccount(accountIdB);
        _lobby.Groups.CreateGroup(accountIdA);
        _lobby.Groups.CreateGroup(accountIdB);
        var (_, conn, registry) = MakeModule(accountIdA);

        registry.Dispatch(new FriendUpdateRequest
        {
            FriendHandle = $"TestFriend#{accountIdB}",
            FriendAccountId = accountIdB,
            FriendOperation = FriendOperation.Remove,
            RequestId = 3
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<FriendUpdateResponse>(conn.Sent[0]);
        AssertLocalization(response.LocalizedFailure, "NotFriendsWithPlayer", "FriendUpdateResponse");
    }

    // Case 4: FriendOperation.Block from AccountA targeting AccountB (not previously blocked) →
    // FriendUpdateResponse success + FriendStatusNotification (RefreshFriendList), in that order.
    [Fact]
    public void FriendUpdate_Block_NewBlock_SuccessAndFriendStatusNotification()
    {
        using var scope = new ClientNotifierScope(_lobby);

        long accountIdA = TestIds.Next();
        long accountIdB = TestIds.Next();
        MakeAccount(accountIdA);
        MakeAccount(accountIdB);
        _lobby.Groups.CreateGroup(accountIdA);
        _lobby.Groups.CreateGroup(accountIdB);
        var (_, conn, registry) = MakeModule(accountIdA);

        registry.Dispatch(new FriendUpdateRequest
        {
            FriendHandle = $"TestFriend#{accountIdB}",
            FriendAccountId = accountIdB,
            FriendOperation = FriendOperation.Block,
            RequestId = 4
        });

        Assert.Equal(2, conn.Sent.Count);
        var response = Assert.IsType<FriendUpdateResponse>(conn.Sent[0]);
        Assert.Null(response.LocalizedFailure);
        Assert.IsType<FriendStatusNotification>(conn.Sent[1]);
    }

    // Case 5: Self-operation — FriendOperation.Add targeting own AccountId →
    // FriendUpdateResponse with CannotFriendYourself failure.
    [Fact]
    public void FriendUpdate_AddSelf_CannotFriendYourselfError()
    {
        using var scope = new ClientNotifierScope(_lobby);

        long accountId = TestIds.Next();
        MakeAccount(accountId);
        _lobby.Groups.CreateGroup(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new FriendUpdateRequest
        {
            FriendHandle = $"TestFriend#{accountId}",
            FriendAccountId = accountId,
            FriendOperation = FriendOperation.Add,
            RequestId = 5
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<FriendUpdateResponse>(conn.Sent[0]);
        AssertLocalization(response.LocalizedFailure, "CannotFriendYourself", "FriendUpdateResponse");
    }

    // A friend request and its answer, by two connections: each account has its half saved, and an account read before
    // does not change
    [Fact]
    public void AddThenAccept_FriendsBothWays()
    {
        using var scope = new ClientNotifierScope(_lobby);
        long requester = TestIds.Next();
        long requestee = TestIds.Next();
        MakeAccount(requester);
        PersistedAccountData before = MakeAccount(requestee);
        var (_, _, requesterRegistry) = MakeModule(requester);
        var (_, _, requesteeRegistry) = MakeModule(requestee);

        requesterRegistry.Dispatch(new FriendUpdateRequest
        {
            FriendHandle = $"TestFriend#{requestee}",
            FriendAccountId = requestee,
            FriendOperation = FriendOperation.Add,
        });

        Assert.Contains(requester, GetSocial(requestee).GetIncomingFriendRequests());
        Assert.Contains(requestee, GetSocial(requester).GetOutgoingFriendRequests());
        Assert.Empty(before.SocialComponent.GetIncomingFriendRequests());

        requesteeRegistry.Dispatch(new FriendUpdateRequest
        {
            FriendHandle = $"TestFriend#{requester}",
            FriendAccountId = requester,
            FriendOperation = FriendOperation.Accept,
        });

        foreach ((long accountId, long friend) in new[] { (requester, requestee), (requestee, requester) })
        {
            Assert.Contains(friend, GetSocial(accountId).FriendInfo.Keys);
            Assert.Empty(GetSocial(accountId).GetIncomingFriendRequests());
            Assert.Empty(GetSocial(accountId).GetOutgoingFriendRequests());
        }
    }

    [Fact]
    public void BlockThenUnblock_NotBlocked()
    {
        using var scope = new ClientNotifierScope(_lobby);
        long accountId = TestIds.Next();
        long blocked = TestIds.Next();
        MakeAccount(accountId);
        MakeAccount(blocked);
        var (_, conn, registry) = MakeModule(accountId);

        Dispatch(FriendOperation.Block);
        Assert.True(GetSocial(accountId).IsBlocked(blocked));

        conn.Sent.Clear();
        Dispatch(FriendOperation.Unblock);
        Assert.False(GetSocial(accountId).IsBlocked(blocked));
        Assert.Null(Assert.IsType<FriendUpdateResponse>(conn.Sent[0]).LocalizedFailure);

        void Dispatch(FriendOperation operation) => registry.Dispatch(new FriendUpdateRequest
        {
            FriendHandle = $"TestFriend#{blocked}",
            FriendAccountId = blocked,
            FriendOperation = operation,
        });
    }

    // Saved for the one who wrote it only
    [Fact]
    public void Note_SavedForAFriend()
    {
        using var scope = new ClientNotifierScope(_lobby);
        long accountId = TestIds.Next();
        long friend = TestIds.Next();
        MakeAccount(accountId).SocialComponent.GetOrCreateFriendInfo(friend);
        MakeAccount(friend).SocialComponent.GetOrCreateFriendInfo(accountId);
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new FriendUpdateRequest
        {
            FriendHandle = $"TestFriend#{friend}",
            FriendAccountId = friend,
            FriendOperation = FriendOperation.Note,
            StringData = "plays support",
        });

        Assert.Null(Assert.IsType<FriendUpdateResponse>(Assert.Single(conn.Sent)).LocalizedFailure);
        Assert.Equal("plays support", _lobby.Friends.GetFriendNote(accountId, friend));
        Assert.NotEqual("plays support", _lobby.Friends.GetFriendNote(friend, accountId));
    }

    private static SocialComponent GetSocial(long accountId) => DB.Get().AccountDao.GetAccount(accountId).SocialComponent;
}
