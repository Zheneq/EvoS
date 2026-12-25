using System;
using System.Collections.Generic;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Tests.Lib;
using Xunit;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="InviteRules"/>, the checks shared by group and custom game invites.
/// </summary>
public class InviteRulesTest : EvosTest
{
    private const string Target = "a test";

    public InviteRulesTest(ITestOutputHelper output) : base(output)
    {
    }

    private static void AssertLocalization(LocalizationPayload payload, string expectedTerm, string expectedContext)
    {
        Assert.NotNull(payload);
        Assert.Equal(expectedTerm, payload.Term);
        Assert.Equal(expectedContext, payload.Context);
    }

    // Registers a login so that ResolveAccountId can find the account by its handle
    private static string MakeLogin(long accountId)
    {
        string username = $"invitee{accountId}";
        DB.Get().LoginDao.Save(new LoginDao.LoginEntry
        {
            AccountId = accountId,
            Username = username,
            Salt = "",
            Hash = "",
        });
        return $"Invitee{accountId}#{accountId}";
    }

    private static PersistedAccountData MakeAccount(long accountId, params long[] blockedAccounts)
    {
        return new PersistedAccountData
        {
            AccountId = accountId,
            UserName = $"invitee{accountId}",
            Handle = $"Invitee{accountId}#{accountId}",
            SocialComponent = new SocialComponent
            {
                BlockedAccounts = new HashSet<long>(blockedAccounts)
            },
        };
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("Player#123", "Player#123")]
    [InlineData("Player#123(Dev)", "Player#123")]
    [InlineData("\uE000Player#123", "Player#123")] // the mentor icon
    public void CleanHandle_RemovesTags(string handle, string expected)
    {
        Assert.Equal(expected, InviteRules.CleanHandle(handle));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NoSuchPlayer#9999")]
    public void ResolveInvitee_UnknownHandle_PlayerNotFound(string handle)
    {
        var inviter = new RecordingClientConnection { AccountId = TestIds.Next() };

        LocalizationPayload failure = InviteRules.ResolveInvitee(inviter, handle, Target, out long inviteeAccountId);

        AssertLocalization(failure, "PlayerNotFound", "Invite");
        Assert.Equal(0, inviteeAccountId);
    }

    [Fact]
    public void ResolveInvitee_OwnHandle_CantInviteYourself()
    {
        long accountId = TestIds.Next();
        string handle = MakeLogin(accountId);
        var inviter = new RecordingClientConnection { AccountId = accountId };

        LocalizationPayload failure = InviteRules.ResolveInvitee(inviter, handle, Target, out _);

        AssertLocalization(failure, "CantInviteYourself", "Invite");
    }

    [Fact]
    public void ResolveInvitee_OtherPlayer_Resolved()
    {
        long inviteeAccountId = TestIds.Next();
        string handle = MakeLogin(inviteeAccountId);
        var inviter = new RecordingClientConnection { AccountId = TestIds.Next() };

        LocalizationPayload failure = InviteRules.ResolveInvitee(inviter, handle, Target, out long resolved);

        Assert.Null(failure);
        Assert.Equal(inviteeAccountId, resolved);
    }

    [Fact]
    public void CheckInvitee_InviterBlocksInvitee_YouAreBlocking()
    {
        long inviteeAccountId = TestIds.Next();
        PersistedAccountData inviter = MakeAccount(TestIds.Next(), inviteeAccountId);
        PersistedAccountData invitee = MakeAccount(inviteeAccountId);

        LocalizationPayload failure = InviteRules.CheckInvitee(
            new FakeSessionRegistry(), inviter, invitee, invitee.Handle, Target, out bool shadowBanned, out IClientConnection connection);

        AssertLocalization(failure, "YouAreBlocking", "Invite");
        Assert.False(shadowBanned);
        Assert.Null(connection);
    }

    [Fact]
    public void CheckInvitee_InviteeBlocksInviter_ShadowBanned()
    {
        long inviterAccountId = TestIds.Next();
        PersistedAccountData inviter = MakeAccount(inviterAccountId);
        PersistedAccountData invitee = MakeAccount(TestIds.Next(), inviterAccountId);

        LocalizationPayload failure = InviteRules.CheckInvitee(
            new FakeSessionRegistry(), inviter, invitee, invitee.Handle, Target, out bool shadowBanned, out IClientConnection connection);

        Assert.Null(failure);
        Assert.True(shadowBanned);
        Assert.Null(connection);
    }

    [Fact]
    public void CheckInvitee_InviteeOffline_PlayerNotFound()
    {
        PersistedAccountData inviter = MakeAccount(TestIds.Next());
        PersistedAccountData invitee = MakeAccount(TestIds.Next());

        LocalizationPayload failure = InviteRules.CheckInvitee(
            new FakeSessionRegistry(), inviter, invitee, invitee.Handle, Target, out bool shadowBanned, out IClientConnection connection);

        AssertLocalization(failure, "PlayerNotFound", "Invite");
        Assert.False(shadowBanned);
        Assert.Null(connection);
    }

    [Fact]
    public void CheckInvitee_InviteeOnline_GivesTheirConnection()
    {
        PersistedAccountData inviter = MakeAccount(TestIds.Next());
        PersistedAccountData invitee = MakeAccount(TestIds.Next());
        FakeSessionRegistry sessions = new();
        RecordingClientConnection online = sessions.StartSession(invitee.AccountId);

        LocalizationPayload failure = InviteRules.CheckInvitee(
            sessions, inviter, invitee, invitee.Handle, Target, out bool shadowBanned, out IClientConnection connection);

        Assert.Null(failure);
        Assert.False(shadowBanned);
        Assert.Same(online, connection);
    }
}
