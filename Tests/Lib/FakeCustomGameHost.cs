using CentralServer.LobbyServer.CustomGames;

namespace Tests.Lib;

/// <summary>
/// Hand-rolled fake for <see cref="ICustomGameHost"/>, for a custom game no manager lists: what the game asks of its
/// manager does nothing, as the manager does for a game it does not have. Custom games are enabled.
/// </summary>
public class FakeCustomGameHost : ICustomGameHost
{
    public bool Enabled { get; set; } = true;

    public void NotifyUpdate()
    {
    }

    public void DeleteGame(long owner)
    {
    }
}
