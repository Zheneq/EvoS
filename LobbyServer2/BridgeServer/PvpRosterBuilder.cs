using System;
using System.Collections.Generic;
using System.Linq;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Character;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.GameData;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.BridgeServer;

// Roster: the slots of both teams, team A's first; short if a player is not online
// OfflinePlayer: that player, or null
public record PvpRoster(LobbyServerTeamInfo Roster, PersistedAccountData OfflinePlayer);

// Makes the slots of a matchmade game from the players of the match: their own, those of the characters they control
// besides it (proxies), and the bots.
public class PvpRosterBuilder(ISessionRegistry sessions, AccountDao accounts, Random random = null)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(PvpRosterBuilder));

    public PvpRoster Build(List<MatchPlayerData> teamA, List<MatchPlayerData> teamB, GameSubType gameSubType)
    {
        LobbyServerTeamInfo roster = new() { TeamPlayerInfo = [] };
        PersistedAccountData offlinePlayer = FillTeam(roster, teamA, Team.TeamA, gameSubType)
                                             ?? FillTeam(roster, teamB, Team.TeamB, gameSubType);
        return new PvpRoster(roster, offlinePlayer);
    }

    // Adds a team's slots to the roster. Returns a player who is not online, with whom the team stops short, or null.
    private PersistedAccountData FillTeam(
        LobbyServerTeamInfo roster, List<MatchPlayerData> players, Team team, GameSubType gameSubType)
    {
        bool isControlAllBots = HasMod(gameSubType, GameSubType.SubTypeMods.ControlAllBots);
        bool isAntiSocial = HasMod(gameSubType, GameSubType.SubTypeMods.AntiSocial);

        int botNum = team == Team.TeamA ? gameSubType.TeamABots : gameSubType.TeamBBots;
        int multiCharacterAdjustment = players.Select(data => data.NumControlledCharacters).Sum() - players.Count;
        botNum += multiCharacterAdjustment;
        
        int playerNum = (team == Team.TeamA ? gameSubType.TeamAPlayers : gameSubType.TeamBPlayers) - botNum;

        if (playerNum < 0)
        {
            log.Error($"Misconfigured sub type {gameSubType.LocalizedName} with {playerNum} human players in {team}");
            playerNum = 0;
        }

        if (team == Team.TeamA && isAntiSocial && !isControlAllBots)
        {
            int botsForAntiSocial = playerNum - players.Count;
            botNum += botsForAntiSocial;
            playerNum = players.Count;
            log.Info($"Adding {botsForAntiSocial} bots for an antisocial game");
        }

        if (playerNum != players.Count)
        {
            log.Error($"Expected {playerNum} players in {team} but got {players.Count}");
        }

        foreach (MatchPlayerData playerData in players)
        {
            long accountId = playerData.AccountId;
            IClientConnection client = sessions.GetClientConnection(accountId);
            PersistedAccountData account = accounts.GetAccount(accountId);
            if (client == null)
            {
                log.Error($"Tried to add {account.Handle} to a game but they are not connected!");
                return account;
            }
            LobbyServerPlayerInfo playerInfo = LobbyServerPlayerInfo.Of(account, GivenCharacter(playerData, 0));
            playerInfo.ReadyState = ReadyState.Ready;
            playerInfo.TeamId = team;
            playerInfo.PlayerId = roster.TeamPlayerInfo.Count + 1;
            log.Info($"adding player {client.UserName} ({playerInfo.CharacterType}), {client.AccountId} to {team}. readystate: {playerInfo.ReadyState}");
            roster.TeamPlayerInfo.Add(playerInfo);

            for (int i = 0; i < playerData.NumControlledCharacters - 1; i++)
            {
                LobbyServerPlayerInfo proxy = AddBot(roster, team, playerInfo, i, GivenCharacter(playerData, i + 1));
                log.Info($"Adding asymmetric proxy {proxy.CharacterType} for {client.UserName} to {team}");
                botNum--;
            }
        }

        bool isPlayerControllingAllCharacters = isControlAllBots && !(isAntiSocial && team == Team.TeamB);
        LobbyServerPlayerInfo controllingPlayer = isPlayerControllingAllCharacters ? GetControllingPlayer(roster, team) : null;
        for (int i = 0; i < botNum; i++)
        {
            LobbyServerPlayerInfo playerInfo = AddBot(roster, team, controllingPlayer, i);
            log.Info($"Adding bot {playerInfo.CharacterType} to {team}");
        }

        return null;
    }

    private static bool HasMod(GameSubType gameSubType, GameSubType.SubTypeMods mod) =>
        gameSubType.Mods?.Contains(mod) ?? false;

    // The character the match was started with for one of the player's slots (0: their own, then the characters they
    // control besides it), or None for the account's. Placeholders are not characters to play: the queue pads a short
    // list of remote characters with PendingWillFill (AccountComponent.GetLastCharacters).
    private static CharacterType GivenCharacter(MatchPlayerData playerData, int slot)
    {
        CharacterType characterType = playerData.SelectedCharacters.ElementAtOrDefault(slot);
        return CharacterRules.IsPlayable(characterType) ? characterType : CharacterType.None;
    }

    // characterOverride: the character to play; None picks one, or takes the controlling player's last remote
    // character in that slot
    private LobbyServerPlayerInfo AddBot(
        LobbyServerTeamInfo roster,
        Team team,
        LobbyServerPlayerInfo controllingPlayer,
        int botNr,
        CharacterType characterOverride = CharacterType.None)
    {
        CharacterType characterType = characterOverride == CharacterType.None
            ? PickBotCharacter(roster, team)
            : characterOverride;
        LobbyCharacterInfo lobbyCharacterInfo = GetDefaultCharacterInfo(characterType);

        if (controllingPlayer != null)
        {
            PersistedAccountData account = accounts.GetAccount(controllingPlayer.AccountId);
            if (account != null)
            {
                if (characterOverride == CharacterType.None
                    && account.AccountComponent?.LastRemoteCharacters != null
                    && botNr >= 0
                    && botNr < account.AccountComponent.LastRemoteCharacters.Count
                    && account.AccountComponent.LastRemoteCharacters[botNr] != CharacterType.None)
                {
                    characterType = account.AccountComponent.LastRemoteCharacters[botNr];
                }
                CharacterComponent characterComponent = (CharacterComponent)account.CharacterData[characterType].CharacterComponent.Clone();
                lobbyCharacterInfo = LobbyCharacterInfo.Of(account.CharacterData[characterType], characterComponent);
            }
            else
            {
                log.Error($"Controlling player account {controllingPlayer.AccountId} not found. Adding a bot instead.");
            }
        }

        LobbyServerPlayerInfo playerInfo = new LobbyServerPlayerInfo
        {
            ReadyState = ReadyState.Ready,
            IsGameOwner = false,
            TeamId = team,
            PlayerId = roster.TeamPlayerInfo.Count + 1,
            IsNPCBot = controllingPlayer == null,
            Handle = GameWideData.Get().GetCharacterResourceLink(characterType).m_displayName, // TODO localization?
            CharacterInfo = lobbyCharacterInfo,
            ControllingPlayerId = controllingPlayer?.PlayerId ?? 0,
            ControllingPlayerInfo = controllingPlayer,
            CustomGameVisualSlot = 0,
            Difficulty = BotDifficulty.Medium,
            BotCanTaunt = true,
        };

        if (controllingPlayer != null)
        {
            controllingPlayer.ProxyPlayerIds.Add(playerInfo.PlayerId);
            playerInfo.AccountId = controllingPlayer.AccountId;
            playerInfo.Handle = controllingPlayer.Handle;
        }

        roster.TeamPlayerInfo.Add(playerInfo);
        return playerInfo;
    }

    // For a bot, which has no account to take the character's loadout from
    internal static LobbyCharacterInfo GetDefaultCharacterInfo(CharacterType characterType)
    {
        return new LobbyCharacterInfo
        {
            CharacterType = characterType,
            CharacterAbilityVfxSwaps = new CharacterAbilityVfxSwapInfo(),
            CharacterCards = CharacterCardInfo.MakeDefault(),
            CharacterLevel = 1,
            CharacterLoadouts = new List<CharacterLoadout>(),
            CharacterMatches = 0,
            CharacterMods = EvoS.DirectoryServer.Character.CharacterManager.GetDefaultMods(characterType),
            CharacterSkin = new CharacterVisualInfo(),
            CharacterTaunts = new List<PlayerTauntData>()
        };
    }

    private static LobbyServerPlayerInfo GetControllingPlayer(LobbyServerTeamInfo roster, Team team)
    {
        int controllingPlayerId = GetControllingPlayerId(roster, team);
        return roster.TeamPlayerInfo.FirstOrDefault(p => p.PlayerId == controllingPlayerId)
               ?? roster.TeamPlayerInfo.FirstOrDefault();
    }

    private static int GetControllingPlayerId(LobbyServerTeamInfo roster, Team team)
    {
        // Default hardcoded values
        int defaultTeamAPlayerId = 1;
        int defaultTeamBPlayerId = 5;

        LobbyServerPlayerInfo teamALeader = GetTeamLeader(roster.TeamAPlayerInfo);
        LobbyServerPlayerInfo teamBLeader = GetTeamLeader(roster.TeamBPlayerInfo);

        int teamAPlayerId = teamALeader?.PlayerId ?? defaultTeamAPlayerId;
        int teamBPlayerId = teamBLeader?.PlayerId ?? defaultTeamBPlayerId;

        return team == Team.TeamA ? teamAPlayerId : teamBPlayerId;
    }

    private static LobbyServerPlayerInfo GetTeamLeader(IEnumerable<LobbyServerPlayerInfo> teamPlayerInfo)
    {
        return teamPlayerInfo.FirstOrDefault(p => p.GroupLeader);
    }

    private CharacterType PickBotCharacter(LobbyServerTeamInfo roster, Team team)
    {
        HashSet<CharacterType> teammateCharacters = roster.TeamInfo(team)
            .Select(tm => tm.CharacterType)
            .ToHashSet();
        return CharacterRules.PickCharacter(teammateCharacters, teammateCharacters, forBot: true, random);
    }
}
