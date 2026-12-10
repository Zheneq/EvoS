#nullable enable
namespace CentralServer.LobbyServer;

/// <summary>
/// The service token something was created with on the service API: a match event or a map pick/ban session. It is the
/// token's: on that API only the token sees and runs it. Admins see and run everything.
/// </summary>
public record ServiceTokenOwner(string Id, string Name);
