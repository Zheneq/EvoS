#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Claims;
using CentralServer.LobbyServer.Chat;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using static CentralServer.ApiServer.ConfirmationPromptController;

namespace CentralServer.ApiServer;

/// <summary>
/// The service API's confirmation prompts (<see cref="ConfirmationPromptManager"/>, <see cref="ServiceScope.Prompts"/>):
/// a service puts yes/no questions to players as an admin does, with the admin API's models and answers
/// (<see cref="ConfirmationPromptController"/>), but sees and cancels only its own. A prompt is the token's it was
/// created with (<see cref="ConfirmationPromptDao.ConfirmationPrompt.Owner"/>), and to a token any other prompt, an
/// admin's or another token's, does not exist: it is not listed, and asking for it answers 404. Admins see and cancel
/// every prompt.
/// </summary>
public static class ServiceApiPromptController
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ServiceApiPromptController));

    private const string Scope = "Scope: `Prompts`.";
    private const string NotFoundAsGet = "404 (`NotFound`) if there is no such prompt of the token's";

    public static void MapRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/service/prompt", ListPrompts)
            .RequireScope(ServiceScope.Prompts)
            .WithTags("Prompts")
            .WithSummary("The calling token's prompts")
            .WithDescription(
                "The token's pending prompts and the ones finished in the last day, newest first, as " +
                "`GET /api/service/prompt/{id}` shows them. Prompts an admin or another token created are not " +
                $"listed. {Scope}")
            .Produces<PromptsResponse>();

        app.MapGet("/api/service/prompt/{id:guid}", GetPrompt)
            .RequireScope(ServiceScope.Prompts)
            .WithTags("Prompts")
            .WithSummary("A prompt of the calling token")
            .WithDescription(
                "The prompt's `state`: `Pending` until it is finished, then `Confirmed` or `Declined` by the " +
                "player's answer, `Cancelled`, or `Expired` if the player did not answer by `expiresAt`. Each but " +
                "`Pending` is final, and `finishedAt` is when the prompt got it. A finished prompt is shown for a day " +
                "after it finished, then it is gone. `handle` is the player's.\n\n" +
                $"Refused with {NotFoundAsGet}: an admin's and another token's are not shown. {Scope}")
            .Produces<PromptModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound);

        app.MapPost("/api/service/prompt", CreatePrompt)
            .RequireScope(ServiceScope.Prompts)
            .WithTags("Prompts")
            .WithSummary("Ask a player a yes/no question")
            .WithDescription(
                "Creates a `Pending` prompt, which is the calling token's: on this API only the token sees and " +
                "cancels it, and only the token gets its webhook, `prompt.finished` (in this API's description), " +
                "when it is finished, whichever way. The lobby's `Confirm` chat bot whispers its `text` to the " +
                "player (`accountId`), who answers by whispering back `yes` or `1` to confirm, or `no` or `0` to " +
                "decline; anything else is asked again. A player is shown one prompt at a time, their oldest pending " +
                "one, whoever created it: at once if they are online and are shown no other, else when they log in, " +
                "or a few seconds after the one they were shown is finished. It is shown again at each login until " +
                "it is finished. The player is told when the prompt they are shown is cancelled or expires.\n\n" +
                $"`text` is trimmed, and {ConfirmationPromptManager.MaxTextLength} characters at most. " +
                "`lifetimeMinutes` is how long the prompt waits for an answer, from " +
                $"{(int)ConfirmationPromptManager.MinLifetime.TotalMinutes} to " +
                $"{(int)ConfirmationPromptManager.MaxLifetime.TotalMinutes} (7 days), and " +
                $"{(int)ConfirmationPromptManager.DefaultLifetime.TotalMinutes} (a day) if left out; one not answered " +
                "in time is `Expired`.\n\n" +
                "A token may have only so many prompts pending: " +
                $"{ConfirmationPromptManager.DefaultServiceMaxPendingPerPlayer} for each player and " +
                $"{ConfirmationPromptManager.DefaultServiceMaxPending} in all, unless the lobby is configured " +
                "otherwise. Prompts an admin or another token created do not count.\n\n" +
                "Refused with 400 for no text, a text too long or a lifetime out of range (`InvalidRequest`), or no " +
                "such player (`UnknownPlayer`); and 409 if the token has as many prompts pending for the player as " +
                "it may (`TooManyPendingForPlayer`), or in all (`TooManyPending`), until one of them is finished. " +
                Scope)
            .Produces<PromptModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status400BadRequest)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);

        app.MapPost("/api/service/prompt/{id:guid}/cancel", CancelPrompt)
            .RequireScope(ServiceScope.Prompts)
            .WithTags("Prompts")
            .WithSummary("Cancel a prompt")
            .WithDescription(
                "From `Pending` to `Cancelled`, which is final. If the player is shown the prompt, they are told, " +
                "and shown their next one a few seconds later. The token gets a `prompt.finished` webhook, as it " +
                "does when an admin cancels the prompt.\n\n" +
                $"Refused with {NotFoundAsGet}, and 409 (`NotPending`) for a prompt that is finished already: " +
                $"answered, cancelled or expired. {Scope}")
            .Produces<PromptModel>()
            .Produces<ServiceApiErrorModel>(StatusCodes.Status404NotFound)
            .Produces<ServiceApiErrorModel>(StatusCodes.Status409Conflict);
    }

    // The manager and the DAO come from the API server's container, which hands out the lobby's services
    public static IResult ListPrompts(ClaimsPrincipal user, ConfirmationPromptManager prompts, AccountDao accounts)
    {
        if (!TryGetToken(user, out ConfirmationPromptDao.PromptOwner? token))
        {
            return Results.Unauthorized();
        }
        return Results.Ok(new PromptsResponse
        {
            prompts = prompts.GetPrompts(token.Id).Select(prompt => ToModel(prompt, accounts)).ToList(),
        });
    }

    public static IResult GetPrompt(
        Guid id,
        ClaimsPrincipal user,
        ConfirmationPromptManager prompts,
        AccountDao accounts)
    {
        if (!TryGetToken(user, out ConfirmationPromptDao.PromptOwner? token))
        {
            return Results.Unauthorized();
        }
        ConfirmationPromptDao.ConfirmationPrompt? prompt = prompts.GetPrompt(id);
        return prompt is not null && IsOwn(prompt, token)
            ? Results.Ok(ToModel(prompt, accounts))
            : Answer(NotFound(id), accounts);
    }

    public static IResult CreatePrompt(
        [FromBody] CreatePromptRequest data,
        ClaimsPrincipal user,
        ConfirmationPromptManager prompts,
        AccountDao accounts)
    {
        if (!TryGetToken(user, out ConfirmationPromptDao.PromptOwner? token))
        {
            return Results.Unauthorized();
        }

        TimeSpan? lifetime = data.lifetimeMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null;
        ConfirmationPromptResult result = prompts.Create(data.accountId, data.text, lifetime, token);
        log.Info($"SERVICE PROMPT CREATE by {Describe(token)}: for {data.accountId}: "
                 + (result.Succeeded ? $"created {result.Prompt!.Id}" : $"{result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    public static IResult CancelPrompt(
        Guid id,
        ClaimsPrincipal user,
        ConfirmationPromptManager prompts,
        AccountDao accounts)
    {
        if (!TryGetToken(user, out ConfirmationPromptDao.PromptOwner? token))
        {
            return Results.Unauthorized();
        }

        // The owner never changes, so the prompt is still the token's when it is cancelled
        ConfirmationPromptResult result = prompts.GetPrompt(id) is { } prompt && IsOwn(prompt, token)
            ? prompts.Cancel(prompt.Id)
            : NotFound(id);
        log.Info($"SERVICE PROMPT CANCEL by {Describe(token)}: {id}"
                 + (result.Succeeded ? "" : $": {result.Error}: {result.Message}"));
        return Answer(result, accounts);
    }

    private static bool TryGetToken(
        ClaimsPrincipal user,
        [NotNullWhen(true)] out ConfirmationPromptDao.PromptOwner? token)
    {
        string? id = user.FindFirstValue(ClaimTypes.NameIdentifier);
        token = id is null
            ? null
            : new ConfirmationPromptDao.PromptOwner { Id = id, Name = user.FindFirstValue(ClaimTypes.Name) ?? "" };
        return token is not null;
    }

    private static bool IsOwn(
        ConfirmationPromptDao.ConfirmationPrompt prompt,
        ConfirmationPromptDao.PromptOwner token) => prompt.Owner?.Id == token.Id;

    private static ConfirmationPromptResult NotFound(Guid id) =>
        ConfirmationPromptResult.Fail(ConfirmationPromptError.NotFound, $"No prompt {id}");

    // As the admin API answers it, with the service API's body
    private static IResult Answer(ConfirmationPromptResult result, AccountDao accounts)
    {
        return result.Succeeded
            ? Results.Ok(ToModel(result.Prompt!, accounts))
            : Refused(result.Error,
                new ServiceApiErrorModel { message = result.Message, error = result.Error.ToString() });
    }

    private static string Describe(ConfirmationPromptDao.PromptOwner token) =>
        $"service token {token.Id} '{token.Name}'";
}
