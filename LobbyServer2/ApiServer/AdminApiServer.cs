using System;
using EvoS.DirectoryServer;
using EvoS.DirectoryServer.Account;
using EvoS.Framework;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.Static;
using log4net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Prometheus;

namespace CentralServer.ApiServer;

public class AdminApiServer : ApiServer
{
    public AdminApiServer()
        : base(
            LogManager.GetLogger(typeof(AdminApiServer)),
            EvosConfiguration.GetAdminApiKey(),
            EvosConfiguration.GetAdminApiPort(),
            EvosAuth.Context.ADMIN_API)
    {
        if (EvosConfiguration.GetDevMode() && EvosConfiguration.GetDBConfig().Type == EvosConfiguration.DBType.None)
        {
            try
            {
                long accountId = LoginManager.Register("admin", "admin", ignoreConditions: true);
                LoginManager.CreateAccount(accountId, "admin");
                DB.Get().AccountDao.Update(accountId, AccountParts.Account, account => account.AccountComponent.SetIsDev(true));
                log.Info("Created a debug admin account");
            }
            catch (Exception e)
            {
                log.Info("Failed to create a debug admin account", e);
            }
        }
    }

    protected override void ConfigureBuilder(WebApplicationBuilder builder)
    {
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("api_readonly", policy => policy.RequireRole("api_readonly"))
            .AddPolicy("api_admin", policy => policy.RequireRole("api_admin"));
        builder.Services.AddMetricServer(options =>
        {
            options.Port = EvosConfiguration.GetMetricsPort();
        });
    }

    protected override void ConfigureApp(WebApplication app)
    {
        app.MapPost("/api/admin/login", Login).AllowAnonymous();
        app.MapGet("/api/admin/lobby/status", StatusController.GetStatus).RequireAuthorization("api_readonly");
        app.MapPost("/api/admin/lobby/broadcast", AdminController.Broadcast).RequireAuthorization("api_admin");
        app.MapPut("/api/admin/lobby/motd/{type}", AdminController.SetMotd).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/lobby/motd/{type}", AdminController.GetMotd).AllowAnonymous();
        app.MapPut("/api/admin/queue/paused", AdminController.PauseQueue).RequireAuthorization("api_admin");
        app.MapPut("/api/admin/server/shutdown", AdminController.ScheduleShutdown).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/server/shutdowngame", AdminController.ShutDownServer).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/proxy/reload", AdminController.ReloadProxyConfig).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/player/find", PlayerController.FindUser).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/player/details", PlayerController.GetUser).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/details", PlayerController.GetUsers).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/muted", PlayerController.MuteUser).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/banned", PlayerController.BanUser).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/vip", PlayerController.SetVip).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/queuePenalty/clear", PlayerController.ClearQueuePenalty).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/player/gameTypeBlocks", GameTypeBlockController.GetBlocks).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/gameTypeBlocks", GameTypeBlockController.AddBlock).RequireAuthorization("api_admin");
        app.MapPut("/api/admin/player/gameTypeBlocks", GameTypeBlockController.EditBlock).RequireAuthorization("api_admin");
        app.MapDelete("/api/admin/player/gameTypeBlocks", GameTypeBlockController.LiftBlock).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/whisper", PlayerController.SendWhisper).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/adminMessage", PlayerController.SendAdminMessage).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/player/adminMessage", PlayerController.GetAdminMessages).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/generateTempPassword", PlayerController.GenerateTempPassword).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/registrationCode", RegistrationController.IssueRegistrationCode).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/player/registrationCode", RegistrationController.GetRegistrationCodes).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/player/usernameRequests", RegistrationController.GetUsernameRequests).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/usernameRequest/confirm", RegistrationController.ConfirmUsernameRequest).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/player/usernameRequest/decline", RegistrationController.DeclineUsernameRequest).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/player/matches", MatchController.GetMatchHistory).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/moderation/chatHistory", ModerationController.GetChatHistory).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/moderation/sentFeedback", ModerationController.GetSentFeedback).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/moderation/receivedFeedback", ModerationController.GetReceivedFeedback).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/match", MatchController.GetMatch).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/event", MatchEventController.ListEvents).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/event/subTypes", MatchEventController.GetSubTypes).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/event/{id:guid}", MatchEventController.GetEvent).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/event", MatchEventController.CreateEvent).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/event/{id:guid}/activate", MatchEventController.ActivateEvent).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/event/{id:guid}/start", MatchEventController.StartMatch).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/event/{id:guid}/complete", MatchEventController.CompleteEvent).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/event/{id:guid}/cancel", MatchEventController.CancelEvent).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/prompt", ConfirmationPromptController.GetPrompts).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/prompt/settings", ConfirmationPromptController.GetSettings).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/prompt/{id:guid}", ConfirmationPromptController.GetPrompt).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/prompt", ConfirmationPromptController.CreatePrompt).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/prompt/{id:guid}/cancel", ConfirmationPromptController.CancelPrompt).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/mapPickBan", MapPickBanController.GetSessions).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/mapPickBan/settings", MapPickBanController.GetSettings).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/mapPickBan/{id:guid}", MapPickBanController.GetSession).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/mapPickBan", MapPickBanController.StartSession).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/mapPickBan/{id:guid}/abort", MapPickBanController.AbortSession).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/tournament", TournamentController.GetTournaments).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/tournament/{id:guid}", TournamentController.GetTournament).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/tournament", TournamentController.CreateTournament).RequireAuthorization("api_admin");
        app.MapPut("/api/admin/tournament/{id:guid}", TournamentController.RenameTournament).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/tournament/{id:guid}/end", TournamentController.EndTournament).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/gameServer/keys", GameServerKeyController.GetKeys).RequireAuthorization("api_readonly");
        app.MapPost("/api/admin/gameServer/keys/{fingerprint}", GameServerKeyController.SetKeyStatus).RequireAuthorization("api_admin");
        app.MapGet("/api/admin/service/token", ServiceTokenController.GetTokens).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/service/token", ServiceTokenController.CreateToken).RequireAuthorization("api_admin");
        app.MapPost("/api/admin/service/token/{id}/revoke", ServiceTokenController.RevokeToken).RequireAuthorization("api_admin");
        app.MapPut("/api/admin/service/token/{id}/webhook", ServiceTokenController.SetWebhook).RequireAuthorization("api_admin");

        app.UseAuthorization();
    }

    protected override bool LoginFilter(HttpContext httpContext, LoginModel authInfo, PersistedAccountData account)
    {
        return account.AccountComponent.IsDev();
    }
}