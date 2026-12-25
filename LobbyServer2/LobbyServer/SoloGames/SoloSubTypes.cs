using System.Collections.Generic;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.SoloGames;

/// <summary>The sub types of the solo games, which are not configured in files as the catalog's are.</summary>
public static class SoloSubTypes
{
    public static readonly List<GameSubType> Practice =
    [
        new()
        {
            LocalizedName = "Practice@SubTypes",
            GameMapConfigs = [new GameMapConfig(Maps.VR_Practice, true)],
            RewardBucket = GameBalanceVars.GameRewardBucketType.NoRewards,
            PersistedStatBucket = PersistedStatBucket.DoNotPersist,
            TeamAPlayers = 1,
            TeamABots = 0,
            TeamBPlayers = 0,
            TeamBBots = 0,
            Mods =
            [
                GameSubType.SubTypeMods.AllowPlayingLockedCharacters,
                GameSubType.SubTypeMods.HumansHaveFirstSlots,
                GameSubType.SubTypeMods.AntiSocial
            ],
            TeamComposition = new TeamCompositionRules
            {
                Rules = new Dictionary<TeamCompositionRules.SlotTypes, FreelancerSet>
                {
                    {
                        TeamCompositionRules.SlotTypes.A1, new FreelancerSet
                        {
                            Roles = [CharacterRole.Tank, CharacterRole.Assassin, CharacterRole.Support]
                        }
                    }
                }
            }
        }
    ];

    public static readonly List<GameSubType> Tutorial =
    [
        new()
        {
            LocalizedName = "Tutorial@Global",
            GameMapConfigs = [new GameMapConfig(Maps.CargoShip_Tutorial1, true)],
            RewardBucket = GameBalanceVars.GameRewardBucketType.NoRewards,
            PersistedStatBucket = PersistedStatBucket.DoNotPersist,
            TeamAPlayers = 1,
            TeamABots = 0,
            TeamBPlayers = 0,
            Mods = [GameSubType.SubTypeMods.AllowPlayingLockedCharacters, GameSubType.SubTypeMods.AntiSocial]
        }
    ];
}
