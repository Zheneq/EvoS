using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Config;
using CentralServer.Proxy;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using log4net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;

namespace CentralServer.ApiServer
{
    public static class AdminController
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(AdminController));

        public class PauseQueueModel
        {
            public bool Paused { get; set; }
        }

        public static IResult PauseQueue([FromBody] PauseQueueModel data, ClaimsPrincipal user, AdminManager admin)
        {
            if (!ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
            {
                return error;
            }
            admin.PauseQueue(adminAccountId, data.Paused);
            return Results.Ok();
        }

        public class PendingShutdownModel
        {
            [JsonConverter(typeof(JsonStringEnumConverter))]
            public CentralServer.PendingShutdownType Type { get; set; }
        }

        public static IResult ScheduleShutdown([FromBody] PendingShutdownModel data, ClaimsPrincipal user, AdminManager admin)
        {
            if (!ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
            {
                return error;
            }

            log.Info($"{adminHandle} updated pending shutdown state: {data.Type}");
            admin.ScheduleShutdown(adminAccountId, data.Type);
            return Results.Ok();
        }

        public class BroadcastModel
        {
            public string Msg { get; set; }
            public bool Popup { get; set; } = true;
        }

        public static IResult Broadcast([FromBody] BroadcastModel data, ClaimsPrincipal user, ChatManager chat)
        {
            if (!ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
            {
                return error;
            }
            log.Info($"Broadcast {adminHandle} (popup={data.Popup}): {data.Msg}");
            if (data.Msg.IsNullOrEmpty())
            {
                return Results.BadRequest();
            }
            chat.Broadcast(data.Msg, data.Popup);
            return Results.Ok();
        }

        public class ServerMessageModel
        {
            public ServerMessage Msg { get; set; }
            public string Severity { get; set; }

            public static ServerMessageModel Of(MiscDao.ServerMessageEntry e)
            {
                return e is not null
                    ? new ServerMessageModel
                    {
                        Msg = e.Message,
                        Severity = e.Severity.ToString(),
                    }
                    : new ServerMessageModel
                    {
                        Msg = new ServerMessage(),
                        Severity = EvosServerMessageSeverity.Warning.ToString(),
                    };
            }
        }

        public static IResult SetMotd(
            [FromBody] ServerMessageModel data, ClaimsPrincipal user, string type, MiscDao misc)
        {
            if (!ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
            {
                return error;
            }

            if (!Enum.TryParse(type, true, out EvosServerMessageType messageType))
            {
                return Results.NotFound();
            }

            if (!Enum.TryParse(data.Severity, true, out EvosServerMessageSeverity messageSeverity))
            {
                return Results.BadRequest();
            }

            log.Info($"MOTD {type} {adminHandle}: [{data.Severity}] {data.Msg.EN}");
            misc.SaveEntry(new MiscDao.ServerMessageEntry
                {
                    _id = messageType.ToString(),
                    Message = data.Msg,
                    Severity = messageSeverity
                });
            return Results.Ok();
        }

        public static IResult GetMotd(string type, MiscDao misc)
        {
            if (!Enum.TryParse(type, true, out EvosServerMessageType messageType))
            {
                return Results.NotFound();
            }

            ServerMessageModel motd = ServerMessageModel.Of(
                misc.GetEntry(messageType.ToString()) as MiscDao.ServerMessageEntry);
            return Results.Json(motd);
        }

        public static bool ValidateAdmin(
            ClaimsPrincipal user,
            out IResult error,
            out long adminAccountId,
            out string adminHandle)
        {
            error = null;
            adminAccountId = 0;
            adminHandle = user.FindFirstValue(ClaimTypes.Name);
            if (adminHandle == null || !long.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out adminAccountId))
            {
                error = Results.Unauthorized();
                return false;
            }

            return true;
        }

        public class ShutdownModel
        {
            public string processCode { get; set; }
        }

        public static IResult ShutDownServer([FromBody] ShutdownModel data, ClaimsPrincipal user, IGameRegistry registry)
        {
            if (!ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
            {
                return error;
            }

            if (data.processCode == null)
            {
                return Results.BadRequest();
            }

            List<Game> games = registry.GetGames();
            if (games == null)
            {
                return Results.NotFound();
            }
            else
            {
                foreach (Game game in games)
                {
                    if (game.ProcessCode == data.processCode)
                    {
                        game.AdminEndGame(GameResult.NoResult);
                        return Results.Ok();
                    }
                }
            }
            return Results.NotFound();
        }

        public static IResult ReloadProxyConfig(ClaimsPrincipal user)
        {
            if (!ValidateAdmin(user, out IResult error, out long adminAccountId, out string adminHandle))
            {
                return error;
            }

            bool result = ProxyConfiguration.Invalidate();
            
            return result ? Results.Ok() : Results.InternalServerError();
        }
    }
}