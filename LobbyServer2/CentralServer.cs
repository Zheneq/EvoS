using System;
using System.Net.WebSockets;
using System.Threading.Tasks;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Discord;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Misc;
using log4net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CentralServer
{
    public class CentralServer
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(CentralServer));

        private static WebApplication _app;
        private static Task _appRunTask;

        // Returns the lobby's container, for the directory server
        public static async Task<IServiceProvider> Init(string[] args, Action stopDirectoryServer)
        {
            EvosConfiguration.ValidateConfiguration();
            EvoS.DirectoryServer.Account.LoginManager.ValidateConfiguration();
            int port = EvosConfiguration.GetLobbyServerPort();

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddLog4Net(new Log4NetProviderOptions("log4net.xml")
            {
                LogLevelTranslator = new ApiServer.ApiServer.CustomLogLevelTranslator(),
            });
            builder.Services.AddLobbyServices();
            builder.Services.AddLobbyBackgroundServices();
            _app = builder.Build();
            LobbyServices.Activate(_app.Services);
            LobbyMetrics.Register(_app.Services);
            _app.Services.GetRequiredService<LobbyShutdown>().SetHost(
                stopDirectoryServer,
                // Not StopAsync: RunUntilStopped stops the app on this signal, and it would stop twice
                _app.Lifetime.StopApplication);

            _app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = EvosConfiguration.GetLobbyServerTimeOut()
            });
            _app.Map("/LobbyGameClientSessionManager",
                sub => sub.Run(context => AcceptConnection(context,
                    context.RequestServices.GetRequiredService<LobbyServerProtocol>(),
                    // Ping game clients and drop those that stop answering, so that a crashed client does not stay
                    // online until TCP gives up. Game servers keep the one-way keep-alive.
                    new WebSocketAcceptContext { KeepAliveTimeout = EvosConfiguration.GetLobbyServerKeepAliveTimeout() })));
            _app.Map("/BridgeServer",
                sub => sub.Run(context => AcceptConnection(context,
                    context.RequestServices.GetRequiredService<BridgeServerProtocol>())));

            _app.Urls.Add($"http://0.0.0.0:{port}");
            await _app.StartAsync();
            _appRunTask = RunUntilStopped(_app);
            log.Info($"Started lobby server on port {port}");

            if (EvosConfiguration.GetGameServerExecutable().IsNullOrEmpty())
            {
                log.Warn("GameServerExecutable not set in settings.yaml. " +
                         "Automatic game server launch is disabled. Game servers can still connect to this lobby");
            }

            if (EvosConfiguration.GetDevMode())
            {
                log.Warn("Dev mode is enabled. Proceed with caution.");
            }

            return _app.Services;
        }

        private static async Task RunUntilStopped(WebApplication app)
        {
            await using (app)
            {
                await app.WaitForShutdownAsync();
            }
        }

        public static void MainLoop()
        {
            // TODO we were checking that _server.IsListening because it could randomly stop
            // Then we started to use it to trigger shutdown manually
            try
            {
                _appRunTask?.Wait();
            }
            catch (Exception e)
            {
                log.Error("Lobby server host stopped with an error", e);
            }

            ReloadableConfig.ShutdownAll();

            log.Info("Lobby server is not listening, exiting...");
        }

        private static async Task AcceptConnection<TMessage>(
            HttpContext context,
            WebSocketBehaviorBase<TMessage> behavior,
            WebSocketAcceptContext acceptContext = null)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(acceptContext ?? new WebSocketAcceptContext());
            await behavior.RunConnection(socket, context);
        }

        public enum PendingShutdownType
        {
            None,
            Now,
            WaitForGamesToEnd,
            WaitForPlayersToLeave,
        }
    }
}
