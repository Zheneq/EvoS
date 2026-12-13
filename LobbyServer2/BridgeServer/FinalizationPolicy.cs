namespace CentralServer.BridgeServer;

// How a kind of game ends (MatchFinalizer). Each Game subclass passes its preset to Game's constructor.
// ProcessAccolades: the end screen shows accolades and badges (AccoladeUtils).
// SendStats: the game goes to the stats API.
// HasGGWindow: the results wait for the GG window (LobbyConfiguration.GetServerGGTime) to close.
public record FinalizationPolicy(bool ProcessAccolades, bool SendStats, bool HasGGWindow)
{
    public static FinalizationPolicy Pvp => new(ProcessAccolades: true, SendStats: true, HasGGWindow: true);

    public static FinalizationPolicy Custom => new(ProcessAccolades: true, SendStats: true, HasGGWindow: false);

    // Practice and tutorial
    public static FinalizationPolicy Solo => new(ProcessAccolades: false, SendStats: false, HasGGWindow: false);
}
