using System.Collections.Concurrent;
using EvoS.Framework.Network.Static;

namespace CentralServer.LobbyServer.Gamemode
{
    // The bans of the sub types, by name, for the draft (Game's IDraftHost.HasBans). Until a game reads them from the
    // snapshot its match was made with.
    class GameModeManager
    {
        // Filled by the sub type catalog from each snapshot it loads, of every game type
        private static readonly ConcurrentDictionary<string, bool> LocalizedNameToBans = new();

        internal static void RememberBans(SubTypeSnapshot snapshot)
        {
            foreach (GameSubType subType in snapshot.SubTypes)
            {
                LocalizedNameToBans[subType.LocalizedName] = snapshot.HasBans(subType.LocalizedName);
            }
        }

        public static bool GetBans(string name)
        {
            if (LocalizedNameToBans.TryGetValue(name, out bool value))
            {
                return value;
            }
            return false;
        }
    }
}
