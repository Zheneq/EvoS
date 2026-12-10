#nullable enable
namespace CentralServer.ApiServer;

/// <summary>
/// The service token something was created with on the service API, as the APIs answer it (<c>owner</c>): an event
/// (<see cref="MatchEventController"/>) or a prompt (<see cref="ConfirmationPromptController"/>). On the service API
/// only that token sees it. Null for something an admin created.
/// </summary>
public class ServiceTokenOwnerModel
{
    public string id { get; set; } = "";
    public string name { get; set; } = "";
}
