using System.Collections.Generic;
using System.Linq;
using CentralServer.LobbyServer.Matchmaking;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.Gamemode;

// A game type's sub types as loaded from its config files (SubTypeLoader), with what the lobby keeps about them besides
// what the client gets. Not changed once built: a reload builds a new one (SubTypeCatalog). Its sub types are the ones
// the client and the game server are sent, so callers do not change them either; CloneSubTypes gives copies to change.
public sealed class SubTypeSnapshot
{
    private readonly IReadOnlySet<string> _withBans;
    private readonly MatchmakingConfigBundle _matchmakingConfig;

    // subTypes: the sub types file's, then the asymmetric ones (each registered by SubTypeLoader)
    // withBans: the names of the sub types whose draft has bans
    // matchmakingConfig: null for a game type with none, which gets the defaults
    internal SubTypeSnapshot(
        GameType gameType,
        List<GameSubType> subTypes,
        Dictionary<string, AsymmetricSubTypeDescriptor> asymmetricDescriptors,
        IReadOnlySet<string> withBans,
        MatchmakingConfigBundle matchmakingConfig)
    {
        GameType = gameType;
        SubTypes = subTypes;
        AsymmetricDescriptors = asymmetricDescriptors;
        _withBans = withBans;
        _matchmakingConfig = matchmakingConfig ?? new MatchmakingConfigBundle();
    }

    public GameType GameType { get; }

    // The sub types file's, in its order, then the asymmetric ones: a sub type's index is its bit in a sub type mask
    public IReadOnlyList<GameSubType> SubTypes { get; }

    // By the asymmetric sub type's name
    public IReadOnlyDictionary<string, AsymmetricSubTypeDescriptor> AsymmetricDescriptors { get; }

    public int Count => SubTypes.Count;

    public GameSubType GetSubType(int index) => SubTypes[index];

    public List<GameSubType> CloneSubTypes() => SubTypes.Select(subType => subType.Clone()).ToList();

    /// <summary>Whether the sub type of that name is an asymmetric one.</summary>
    public bool IsAsymmetric(string subTypeName) => AsymmetricDescriptors.ContainsKey(subTypeName);

    /// <summary>
    /// The asymmetric sub type in which each player of <paramref name="baseSubTypeName"/> controls
    /// <paramref name="numControlledCharacters"/> characters, or null if there is none.
    /// </summary>
    public AsymmetricSubTypeDescriptor FindAsymmetricDescriptor(string baseSubTypeName, int numControlledCharacters)
    {
        return AsymmetricDescriptors.Values.FirstOrDefault(d =>
            d.BaseSubTypeName == baseSubTypeName && d.NumControlledCharacters == numControlledCharacters);
    }

    // Whether the draft of the sub type of that name has bans (its entry's Bans in the sub types file, which the client
    // is not sent). False for one the file does not have, as for an asymmetric one: its games are played as the base.
    public bool HasBans(string subTypeName) => _withBans.Contains(subTypeName);

    // The sub type's matchmaking config: its own, its base's for an asymmetric one, or the default
    public MatchmakingConfiguration GetConf(string subTypeName)
    {
        if (_matchmakingConfig.subTypes.TryGetValue(subTypeName, out MatchmakingConfiguration config))
        {
            return config;
        }

        if (AsymmetricDescriptors.TryGetValue(subTypeName, out AsymmetricSubTypeDescriptor descriptor))
        {
            return GetConf(descriptor.BaseSubTypeName);
        }

        return _matchmakingConfig.Default;
    }
}
