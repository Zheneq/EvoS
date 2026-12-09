#nullable enable
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using static CentralServer.ApiServer.ConfirmationPromptController;

namespace CentralServer.ApiServer;

/// <summary>
/// Confirmation prompts' webhooks (<see cref="WebhookSender"/>): <see cref="FinishedType"/> to the service token whose
/// prompt it is (<see cref="ConfirmationPromptDao.ConfirmationPrompt.Owner"/>) when it is finished, whichever way:
/// confirmed or declined by the player, cancelled by the token or by an admin, or expired. It has the prompt as the
/// service API shows it, and its timestamp is when the prompt finished. An admin's prompt sends none. A lobby
/// singleton, so that it listens from the lobby's start.
/// </summary>
public sealed class ConfirmationPromptWebhooks
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ConfirmationPromptWebhooks));

    /// <summary>The token's prompt was finished.</summary>
    public const string FinishedType = "prompt.finished";

    private readonly AccountDao _accounts;
    private readonly WebhookSender _webhooks;

    public ConfirmationPromptWebhooks(ConfirmationPromptManager prompts, AccountDao accounts, WebhookSender webhooks)
    {
        _accounts = accounts;
        _webhooks = webhooks;
        prompts.PromptFinished += OnPromptFinished;
    }

    /// <summary>A <see cref="FinishedType"/>'s data.</summary>
    public sealed record FinishedData(PromptModel Prompt);

    private void OnPromptFinished(ConfirmationPromptDao.ConfirmationPrompt prompt)
    {
        if (prompt.Owner is not { } owner)
        {
            return;
        }
        FinishedData data = new(ToModel(prompt, _accounts));
        if (_webhooks.Enqueue(owner.Id, FinishedType, data, prompt.FinishedAt) is null)
        {
            log.Debug($"No {FinishedType} webhook of prompt {prompt.Id} for service token {owner.Id} '{owner.Name}': "
                      + "it is not active or has no webhook");
        }
    }
}
