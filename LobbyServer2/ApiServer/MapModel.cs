#nullable enable
using System.Collections.Generic;
using EvoS.Framework.Network.Static;

namespace CentralServer.ApiServer;

/// <summary>
/// A map as the APIs answer it, the events' (<see cref="MatchEventController"/>) and the map pick/ban sessions'
/// (<see cref="MapPickBanController"/>): its name in the game, which requests give, and the name players see.
/// </summary>
public class MapModel
{
    public string name { get; set; } = "";
    public string displayName { get; set; } = "";

    // The display name of Maps.GetMapName; the name for a map it doesn't have
    public static MapModel Of(string name)
    {
        return new MapModel { name = name, displayName = Maps.GetMapName.GetValueOrDefault(name, name) };
    }
}
