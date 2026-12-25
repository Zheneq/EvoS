using System;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Misc;
using log4net;
using Microsoft.AspNetCore.Builder;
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

            LobbyEndpoints.Map(_app);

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

        public enum PendingShutdownType
        {
            None,
            Now,
            WaitForGamesToEnd,
            WaitForPlayersToLeave,
        }
    }
}
