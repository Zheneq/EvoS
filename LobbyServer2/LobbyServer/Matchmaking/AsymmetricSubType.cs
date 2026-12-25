using System;
using System.Collections.Generic;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.Matchmaking;

/**
 *  Concept

  An asymmetric subtype is a programmatically derived variant of an existing base subtype
  (e.g., the standard 4v4 PvP Deathmatch). In it, one or more players each control N characters
  instead of one, while all other players control one character each. The team still has the same
  total character count (e.g. 4v4) — the asymmetry is only in who controls what.

  ---
  Registration (SubTypeLoader, AsymmetricSubTypeDescriptor)

  Each entry of Config/GameSubTypes/AsymmetricPvP.json (AsymmetricSubTypeConfig) names an asymmetric subtype, its
  base subtype, the number of characters its player controls (NumControlledCharacters), a turn time and extra
  requirements. SubTypeLoader.Load loads them with the subtypes, whenever the sub type catalog (SubTypeCatalog)
  loads PvP, into a fresh list and set of descriptors (a SubTypeSnapshot): RegisterAsymmetricSubType appends the
  advertised GameSubType to the subtype list (giving it a new bit in the SubTypeMask) and stores its
  AsymmetricSubTypeDescriptor. An entry is ignored, with an error logged, if it has no name, or a name another
  subtype has (its base, or one before it); if it controls fewer than 2 characters, or more than a team of its base
  holds; if its base is not found, is asymmetric or has bots; or if one before it has its base and
  NumControlledCharacters. The queue builds its matchmakers for each snapshot, one for each subtype, the asymmetric
  ones included.

  AsymmetricSubTypeDescriptor.CreateAdvertisedSubType() builds the GameSubType the server registers:
  it copies the base subtype, sets TeamABots = 0 / TeamBBots = 0, adds ControlAllBots + NotAllowedForGroups
  to the mod list and overrides the turn time. Its requirements are the base subtype's, then the descriptor's own
  (from config), then VIP access. This is what the client sees in the queue.

  ---
  Queue Eligibility (MatchmakingQueue.FilterSubTypeMask)

  When a group's selected subtypes are filtered, a group loses the asymmetric bits through NotAllowedForGroups
  (only solo players can be asymmetric), and FilterSubTypeMaskForEligibility clears them for a leader below VIP.
  The server enforces no other requirement: the client checks them.

  ---
  Matchmaking — Shared Pool (MatchmakingQueue.GetAndConvertQueuedGroups)

  The asymmetric subtypes of one base share ONE pool. Only the first one registered for the base
  (SkipMatchmaking = false, the primary) runs its matchmaker on it; the others (secondaries) are in the subtype list
  for the client to select but match nothing. The pool holds:
  - the groups queued for any asymmetric subtype of the base, each player controlling that subtype's
    NumControlledCharacters characters,
  - the groups queued for the base subtype, as fillers controlling one character each.
  So players with different NumControlledCharacters values can match together. A group that selected several of
  them is in the pool once for each; a match takes it at most once (MatchmakerBase.MatchScratch).

  The primary's matchmaker uses the base subtype's matchmaking config (Config/Matchmaking/PvP.json), unless the
  config has an entry for the asymmetric subtype itself (SubTypeSnapshot.GetConf). Asymmetric subtypes are matched
  only on ticks where no other subtype found a match (MatchmakingQueue.FindMatches).

  ---
  Matchmaking — Slot Counting (Matchmaker.cs, MatchmakerBase.cs, MatchmakerRanked.cs)

  Each player in the pool carries their NumControlledCharacters (QueuePlayerData), and MatchmakingGroup.Slots is
  their sum. The recursive match-finder in MatchmakerBase.MatchScratch.Team fills a team by Slots, not Players,
  so an asymmetric player controlling 3 characters occupies 3 of the team's 4 slots while being 1 human.
  MatchmakerRanked.GetAsymmetricFactor (weighted by AsymmetricWeight) prefers matches with fewer extra characters,
  in total and for any one player.

  ---
  Match Formation → Game Creation (MatchmakingQueue.StartMatch, PvpGame, Game)

  StartMatch starts the game as the base subtype (descriptor.BaseSubTypeIndex). Each player's MatchPlayerData keeps
  what is asymmetric about them: the subtype they queued for (SubTypeIndex), the number of characters they control
  and the characters to play (the account's last character and last remote characters,
  AccountComponent.GetLastCharacters).

  Each player is shown the game as their own subtype (Game.SendGameAssignmentNotification, and the
  InstanceSubTypeBit of their GameInfoNotification). The game's turn time is the longest among its players'
  subtypes (Game.BuildGameInfo).

  ---
  Team Filling — Proxy Assignment (PvpRosterBuilder.FillTeam, AddBot)

  Right after each player controlling N characters, FillTeam adds N−1 proxies, and expects that many fewer human
  players in the team. AddBot, given the player as the controlling player, creates a proxy LobbyServerPlayerInfo:
  - IsNPCBot = false (it's human-controlled)
  - AccountId / Handle = the controlling player's
  - ControllingPlayerId = the controlling player's PlayerId
  - Character: the one the match was started with for that slot, else the account's LastRemoteCharacters entry for
    it, else a picked one
  - The proxy's PlayerId is added to controllingPlayer.ProxyPlayerIds

  In a draft, the player acts for whichever of their slots is on deck (DraftController.GetDraftActingSlot).

  ---
  ELO (MatchmakingQueue.OnGameEnded, Elo.cs)

  Each player is rated under the ELO key of the subtype they queued for, which the queue puts in their
  QueuePlayerData and the game keeps in their MatchPlayerData:
  - an asymmetric player under the asymmetric subtype's (e.g. "PvP$Asymmetric3Deathmatch@SubTypes"), so that
    ratings are tracked separately per role; their base subtype's ELO does not change,
  - a filler under the base subtype's (e.g. "PvP$Deathmatch@SubTypes").
  MatchmakerRanked seeds each pooled player's own key (the subtype they queued for, not the matchmaker's) the first
  time they are in a pool: an asymmetric key from the base subtype's ELO and confidence, or, if the account has none
  yet, from the game type's ("PvP", which the base's would start from). Without either it stays unset, which reads
  as the default 1500.

  Every team average counts a player once for each character they control: the team's ELO, and its confidence
  factor in the size of the change (k) and in each player's share of it (Elo.GetTeamAverage); in matchmaking, the
  confidence balance of the teams too (MatchmakerRanked.GetTeamConfidenceBalanceFactor). An asymmetric player's
  share of the team's change is scaled by their number of characters, so each team's total is the change for each
  of its characters, and the update is zero-sum when the teams have as many characters each. The game is started as
  the base subtype, so the change is computed with the base subtype's matchmaking config.

  Elo.OnGameEnded deduplicates team lists by AccountId before computing ratings (proxy slots share the
  controlling player's account ID and would otherwise skew averages).

  Confidence: the game is recorded in the match history as the base subtype too (MatchComponent.SubTypeLocTag), and
  each player's entry keeps the subtype they played it as (MatchEntry.SubType, from MatchPlayerData.GetSubType).
  Elo.UpdateConfidence judges a key's decay and upgrades by the player's previous matches played as its subtype. So
  asymmetric games do not count for the base key, base games do not count for an asymmetric one, and neither do
  games of another asymmetric subtype.
 */
public class AsymmetricSubTypeConfig
{
    public string LocalizedName { get; set; }
    public string BaseSubTypeName { get; set; }
    public int NumControlledCharacters { get; set; }
    public TimeSpan TurnTime { get; set; }
    public RequirementCollection Requirements { get; set; }
}

public class AsymmetricSubTypeDescriptor
{
    public string LocalizedName;
    public string BaseSubTypeName;
    public int BaseSubTypeIndex;
    public int SubTypeIndex;
    public bool SkipMatchmaking;
    public int NumControlledCharacters;
    public TimeSpan TurnTime;
    public RequirementCollection Requirements;

    public GameSubType CreateAdvertisedSubType(GameSubType baseSubType)
    {
        GameSubType advertised = baseSubType.Clone();
        advertised.LocalizedName = LocalizedName;
        advertised.TeamABots = 0;
        advertised.TeamBBots = 0;

        advertised.Mods = new List<GameSubType.SubTypeMods>(baseSubType.Mods ?? []);
        if (!advertised.Mods.Contains(GameSubType.SubTypeMods.ControlAllBots))
        {
            advertised.Mods.Add(GameSubType.SubTypeMods.ControlAllBots);
        }
        if (!advertised.Mods.Contains(GameSubType.SubTypeMods.NotAllowedForGroups))
        {
            advertised.Mods.Add(GameSubType.SubTypeMods.NotAllowedForGroups);
        }

        advertised.GameOverrides = new GameValueOverrides { TurnTimeSpan = TurnTime };

        advertised.Requirements = RequirementCollection.Create();
        if (baseSubType.Requirements != null)
        {
            advertised.Requirements.AddRange(baseSubType.Requirements);
        }
        if (Requirements != null)
        {
            advertised.Requirements.AddRange(Requirements);
        }
        advertised.Requirements.Add(new QueueRequirement_AccessLevel { AccessLevel = ClientAccessLevel.VIP });

        return advertised;
    }
}
