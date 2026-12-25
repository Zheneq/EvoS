using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using EvoS.Framework.Network.WebSocket;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// Tests for <see cref="CharacterModule"/> handlers.
/// Joined to [Collection("ClientNotifierSeam")] because GroupManager state is
/// process-global; serializing avoids cross-talk.
/// </summary>
[Collection("ClientNotifierSeam")]
public class CharacterModuleTest : EvosTest
{
    private readonly TestLobby _lobby = new();

    public CharacterModuleTest(ITestOutputHelper output) : base(output)
    {
    }

    private (CharacterModule module, MatchmakingModule matchmaking, RecordingClientConnection conn, CapturingRegistry registry)
        MakeModuleWithRegistry(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var matchmaking = _lobby.MatchmakingModule(conn);
        var module = _lobby.CharacterModule(conn, matchmaking);
        var registry = new CapturingRegistry();
        module.Register(registry);
        return (module, matchmaking, conn, registry);
    }

    private static PersistedAccountData MakeAccount(long accountId, CharacterType character = CharacterType.Archer)
    {
        var account = new PersistedAccountData
        {
            AccountId = accountId,
            Handle = $"Test#{accountId}",
            AccountComponent = new AccountComponent
            {
                LastCharacter = character,
            },
            CharacterData = new Dictionary<CharacterType, PersistedCharacterData>
            {
                { character, new PersistedCharacterData(character) }
            },
        };
        DB.Get().AccountDao.CreateAccount(account);
        return account;
    }

    // Case 1: UpdateRemoteCharacterRequest with empty RemoteSlotIndexes/Characters:
    // one failed UpdateRemoteCharacterResponse, nothing else sent.
    [Fact]
    public void UpdateRemoteCharacter_EmptySlotsAndCharacters_FailedResponseOnly()
    {
        long accountId = TestIds.Next();
        var (_, _, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new UpdateRemoteCharacterRequest
        {
            RequestId = 1,
            RemoteSlotIndexes = Array.Empty<int>(),
            Characters = Array.Empty<CharacterType>()
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<UpdateRemoteCharacterResponse>(conn.Sent[0]);
        Assert.False(response.Success);
    }

    // Case 2: UpdateRemoteCharacterRequest setting a valid character into slot 0 (account
    // whose LastRemoteCharacters is empty): LastRemoteCharacters[0] updated,
    // PlayerAccountDataUpdateNotification + success response sent.
    [Fact]
    public void UpdateRemoteCharacter_ValidCharacterIntoSlot0_UpdatesSlotAndSendsTwoMessages()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId);
        var (_, _, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new UpdateRemoteCharacterRequest
        {
            RequestId = 2,
            RemoteSlotIndexes = new[] { 0 },
            Characters = new[] { CharacterType.BattleMonk }
        });

        Assert.Equal(2, conn.Sent.Count);
        Assert.IsType<PlayerAccountDataUpdateNotification>(conn.Sent[0]);
        var response = Assert.IsType<UpdateRemoteCharacterResponse>(conn.Sent[1]);
        Assert.True(response.Success);

        // Verify the slot was actually updated
        PersistedAccountData updated = DB.Get().AccountDao.GetAccount(accountId);
        Assert.Equal(CharacterType.BattleMonk, updated.AccountComponent.LastRemoteCharacters[0]);
    }

    // Case 3: UpdateRemoteCharacterRequest with a forbidden character (PendingWillFill):
    // ChatNotification warning sent, slot unchanged, failed response.
    [Fact]
    public void UpdateRemoteCharacter_ForbiddenCharacter_ChatWarningAndFailedResponse()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId);
        var (_, _, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new UpdateRemoteCharacterRequest
        {
            RequestId = 3,
            RemoteSlotIndexes = new[] { 0 },
            Characters = new[] { CharacterType.PendingWillFill }
        });

        // ChatNotification for the warning + failed UpdateRemoteCharacterResponse
        Assert.Equal(2, conn.Sent.Count);
        Assert.IsType<ChatNotification>(conn.Sent[0]);
        var response = Assert.IsType<UpdateRemoteCharacterResponse>(conn.Sent[1]);
        Assert.False(response.Success);

        // Slot must be unchanged (list still empty or not set to PendingWillFill)
        PersistedAccountData updated = DB.Get().AccountDao.GetAccount(accountId);
        Assert.DoesNotContain(CharacterType.PendingWillFill, updated.AccountComponent.LastRemoteCharacters);
    }

    [Fact]
    public void PlayerInfoUpdateRequest_CharacterInRemoteSlot_SlotClearedAndSaved()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = MakeAccount(accountId);
        account.AccountComponent.LastRemoteCharacters = [CharacterType.BattleMonk, CharacterType.Archer];
        CopyingAccountStore store = new();
        store.CreateAccount(account);
        _lobby.Groups.CreateGroup(accountId);
        var registry = new CapturingRegistry();
        _lobby.CharacterModule(_lobby.Connect(accountId), accounts: new AccountDaoCached(store)).Register(registry);

        registry.Dispatch(new PlayerInfoUpdateRequest
        {
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate { CharacterType = CharacterType.Archer }
        });

        Assert.Equal(
            [CharacterType.BattleMonk, CharacterType.None],
            store.GetAccount(accountId)!.AccountComponent.LastRemoteCharacters);
    }

    // Case 4: HandlePlayerInfoUpdateRequest selecting a character (update with CharacterType
    // only, no game): AccountComponent.LastCharacter persisted,
    // PlayerAccountDataUpdateNotification + PlayerInfoUpdateResponse sent, one group
    // refresh recorded on the fake connection.
    [Fact]
    public void PlayerInfoUpdateRequest_SelectCharacter_PersistsAndBroadcasts()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId, CharacterType.Archer);
        _lobby.Groups.CreateGroup(accountId);
        var (_, _, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new PlayerInfoUpdateRequest
        {
            RequestId = 4,
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate
            {
                CharacterType = CharacterType.Archer,
            }
        });

        // PlayerAccountDataUpdateNotification + PlayerInfoUpdateResponse
        Assert.Equal(2, conn.Sent.Count);
        Assert.IsType<PlayerAccountDataUpdateNotification>(conn.Sent[0]);
        var infoResponse = Assert.IsType<PlayerInfoUpdateResponse>(conn.Sent[1]);
        Assert.Equal(4, infoResponse.ResponseId);

        // One BroadcastRefreshGroup call
        Assert.Single(conn.GroupRefreshes);

        // LastCharacter persisted
        PersistedAccountData updated = DB.Get().AccountDao.GetAccount(accountId);
        Assert.Equal(CharacterType.Archer, updated.AccountComponent.LastCharacter);
    }

    // Case 5: HandlePlayerInfoUpdateRequest with request.GameType set for a solo-group player:
    // the group's game type is updated.
    [Fact]
    public void PlayerInfoUpdateRequest_WithGameType_UpdatesGroupGameType()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId, CharacterType.Archer);
        _lobby.Groups.CreateGroup(accountId);
        var (_, _, _, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new PlayerInfoUpdateRequest
        {
            RequestId = 5,
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate
            {
                CharacterType = CharacterType.Archer,
            },
            GameType = GameType.Coop
        });

        Assert.Equal(GameType.Coop, _lobby.Groups.GetPlayerGroup(accountId).SelectedGameType);
    }

    // Case 6: HandlePlayerInfoUpdateRequest with ContextualReadyState = Ready
    // (no game, no penalties): the player is ready.
    [Fact]
    public void PlayerInfoUpdateRequest_WithReadyState_SetsReady()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId, CharacterType.Archer);
        _lobby.Groups.CreateGroup(accountId);
        var (_, _, _, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new PlayerInfoUpdateRequest
        {
            RequestId = 6,
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate
            {
                CharacterType = CharacterType.Archer,
                ContextualReadyState = new ContextualReadyState
                {
                    ReadyState = ReadyState.Ready,
                    GameProcessCode = string.Empty
                }
            }
        });

        Assert.True(_lobby.Groups.IsReady(accountId));
    }

    // Case 7: HandlePlayerInfoUpdateRequest for CharacterType.None (no game): failed
    // PlayerInfoUpdateResponse only, neither LastCharacter nor the None character data changes.
    [Fact]
    public void PlayerInfoUpdateRequest_NoneCharacter_FailedResponseOnly()
    {
        long accountId = TestIds.Next();
        PersistedAccountData account = MakeAccount(accountId, CharacterType.Archer);
        account.CharacterData[CharacterType.None] = new PersistedCharacterData(CharacterType.None);
        var (_, _, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new PlayerInfoUpdateRequest
        {
            RequestId = 7,
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate
            {
                CharacterType = CharacterType.None,
                CharacterLoadoutChanges = new CharacterLoadoutUpdate
                {
                    CharacterLoadoutChanges = new List<CharacterLoadout>
                    {
                        new(new CharacterModInfo(), new CharacterAbilityVfxSwapInfo(), "Loadout 0", ModStrictness.AllModes)
                    }
                },
                LastSelectedLoadout = 0,
            }
        });

        Assert.Single(conn.Sent);
        var response = Assert.IsType<PlayerInfoUpdateResponse>(conn.Sent[0]);
        Assert.False(response.Success);
        Assert.Equal("Cannot update player info for None", response.ErrorMessage);
        Assert.Equal(7, response.ResponseId);
        Assert.Empty(conn.GroupRefreshes);

        PersistedAccountData updated = DB.Get().AccountDao.GetAccount(accountId);
        Assert.Equal(CharacterType.Archer, updated.AccountComponent.LastCharacter);
        Assert.Empty(updated.CharacterData[CharacterType.None].CharacterComponent.CharacterLoadouts);
        Assert.Equal(-1, updated.CharacterData[CharacterType.None].CharacterComponent.LastSelectedLoadout);
    }

    // Case 8: HandlePlayerInfoUpdateRequest with a skin only (no game): the skin is applied to the
    // selected character and persisted.
    [Fact]
    public void PlayerInfoUpdateRequest_ValidSkin_Persisted()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId, CharacterType.BattleMonk);
        _lobby.Groups.CreateGroup(accountId);
        var (_, _, conn, registry) = MakeModuleWithRegistry(accountId);
        CharacterVisualInfo skin = new CharacterVisualInfo(1, 1, 0);

        registry.Dispatch(new PlayerInfoUpdateRequest
        {
            RequestId = 8,
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate
            {
                CharacterSkin = skin,
            }
        });

        var response = Assert.IsType<PlayerInfoUpdateResponse>(Assert.Single(conn.Sent));
        Assert.True(response.Success);
        Assert.Equal(skin, response.CharacterInfo.CharacterSkin);

        PersistedAccountData updated = DB.Get().AccountDao.GetAccount(accountId);
        Assert.Equal(skin, updated.CharacterData[CharacterType.BattleMonk].CharacterComponent.LastSkin);
    }

    // Case 9: HandlePlayerInfoUpdateRequest with a skin that does not exist for the selected character
    // (a skin of another character while Fill is selected, no game): the skin is ignored and the
    // response carries the stored one.
    [Fact]
    public void PlayerInfoUpdateRequest_InvalidSkin_Ignored()
    {
        long accountId = TestIds.Next();
        MakeAccount(accountId, CharacterType.PendingWillFill);
        _lobby.Groups.CreateGroup(accountId);
        var (_, _, conn, registry) = MakeModuleWithRegistry(accountId);

        registry.Dispatch(new PlayerInfoUpdateRequest
        {
            RequestId = 9,
            PlayerInfoUpdate = new LobbyPlayerInfoUpdate
            {
                CharacterSkin = new CharacterVisualInfo(1, 1, 0),
            }
        });

        var response = Assert.IsType<PlayerInfoUpdateResponse>(Assert.Single(conn.Sent));
        Assert.True(response.Success);
        Assert.True(response.CharacterInfo.CharacterSkin.IsDefaultSelection());

        PersistedAccountData updated = DB.Get().AccountDao.GetAccount(accountId);
        Assert.True(updated.CharacterData[CharacterType.PendingWillFill].CharacterComponent.LastSkin.IsDefaultSelection());
    }
}
