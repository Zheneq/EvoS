using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Chat;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Matchmaking;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using Discord;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using LobbyGameClientMessages;
using log4net;
using log4net.Core;
using Microsoft.Extensions.Hosting;
using Game = CentralServer.BridgeServer.Game;

namespace CentralServer.LobbyServer.Discord
{
    public class DiscordManager : IHostedService
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(DiscordManager));


        private static readonly string LINE =
            "\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_\\_";
        private static readonly string LINE_LONG = LINE + "\\_\\_\\_\\_\\_\\_\\_" + LINE;

        private readonly DiscordConfiguration conf;

        private readonly DiscordClientWrapper gameLogChannel;
        private readonly DiscordClientWrapper adminChannel;
        private readonly DiscordClientWrapper lobbyChannel;
        private readonly DiscordClientWrapper adminSystemReportChannel;
        private readonly DiscordClientWrapper adminUserReportChannel;
        private readonly DiscordClientWrapper adminClientReportChannel;
        private readonly DiscordClientWrapper adminClientErrorChannel;
        private readonly DiscordClientWrapper adminChatLogChannel;
        private readonly DiscordClientWrapper adminActionLogChannel;
        private DiscordBotWrapper discordBot;

        private readonly ChatManager chat;
        private readonly AdminManager admin;
        private readonly CrashReportManager crashReports;
        private readonly UsernameRequestManager usernameRequests;
        private readonly GameReports gameReports;
        private readonly GameServerKeyManager gameServerKeys;
        private readonly IQueuePenaltyManager queuePenalties;
        private readonly IMatchmakingManager matchmaking;
        private readonly ISessionRegistry sessions;
        private readonly IGroupRegistry groups;
        private readonly AccountDao accounts;
        private readonly LoginDao logins;
        private readonly RegistrationCodeDao registrationCodes;
        private readonly TimeProvider time;

        private readonly CancellationTokenSource cancelTokenSource = new();
        private Task statusLoop = Task.CompletedTask;

        private static readonly DiscordLobbyUtils.Status NO_STATUS = new()
            { totalPlayers = -1, inGame = -1, inQueue = -1 };
        private DiscordLobbyUtils.Status lastStatus = NO_STATUS;

        public DiscordManager(
            ChatManager chat,
            AdminManager admin,
            CrashReportManager crashReports,
            UsernameRequestManager usernameRequests,
            GameReports gameReports,
            GameServerKeyManager gameServerKeys,
            IQueuePenaltyManager queuePenalties,
            IMatchmakingManager matchmaking,
            ISessionRegistry sessions,
            IGroupRegistry groups,
            AccountDao accounts,
            LoginDao logins,
            RegistrationCodeDao registrationCodes,
            TimeProvider time)
        {
            this.chat = chat;
            this.admin = admin;
            this.crashReports = crashReports;
            this.usernameRequests = usernameRequests;
            this.gameReports = gameReports;
            this.gameServerKeys = gameServerKeys;
            this.queuePenalties = queuePenalties;
            this.matchmaking = matchmaking;
            this.sessions = sessions;
            this.groups = groups;
            this.accounts = accounts;
            this.logins = logins;
            this.registrationCodes = registrationCodes;
            this.time = time;

            conf = LobbyConfiguration.GetDiscordConfiguration();
            if (!conf.Enabled)
            {
                log.Info("Discord is not enabled");
                return;
            }

            gameLogChannel = MakeChannel("game log", conf.GameLogChannel);
            adminChannel = MakeChannel("admin", conf.AdminChannel);
            adminSystemReportChannel = MakeChannel("admin system report", conf.AdminSystemReportChannel, adminChannel);
            adminUserReportChannel = MakeChannel("admin user report", conf.AdminUserReportChannel, adminChannel);
            adminClientReportChannel = MakeChannel(
                "admin client report",
                conf.AdminClientReportChannel,
                adminUserReportChannel);
            adminClientErrorChannel = MakeChannel("admin client error", conf.AdminClientErrorChannel);
            adminChatLogChannel = MakeChannel("admin chat log", conf.AdminChatLogChannel, adminChannel);
            adminActionLogChannel = MakeChannel("admin action log", conf.AdminActionLogChannel, adminChannel);
            lobbyChannel = MakeChannel("lobby", conf.LobbyChannel);
        }

        private DiscordClientWrapper MakeChannel(
            string label,
            DiscordChannel channel,
            DiscordClientWrapper fallback = null)
        {
            return DiscordClientWrapper.Create(label, channel, conf) ?? fallback;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            // These do nothing without their channels
            gameServerKeys.AdminAttentionNeeded += SendAdminLogMessageAsync;
            gameReports.OnDodge += SendAdminLogMessageAsync;
            gameReports.OnGameReport += SendGameReport;
            gameReports.OnGameReport += SendAdminGameReport;

            if (lobbyChannel != null)
            {
                statusLoop = SendServerStatusLoop(cancelTokenSource.Token);
                chat.OnGlobalChatMessage += SendGlobalChatMessage;
                chat.OnBroadcastMessage += SendBroadcastToLobbyChannel;
            }

            if (adminChatLogChannel is not null)
            {
                chat.OnChatMessage += SendChatMessageAudit;
            }

            if (adminActionLogChannel is not null)
            {
                admin.OnAdminAction += SendAdminActionAudit;
                admin.OnAdminMessage += SendAdminMessageAudit;
                admin.OnPauseQueue += SendAdminPauseQueueAudit;
                admin.OnClearQueuePenalties += SendAdminClearQueuePenaltyAudit;
                chat.OnBroadcastMessage += SendBroadcastMessageAudit;
            }

            if (adminSystemReportChannel is not null)
            {
                admin.OnScheduleShutdown += SendAdminScheduleShutdownAudit;
                queuePenalties.OnPenalty += SendQueuePenaltyAudit;
                queuePenalties.OnPardon += SendQueuePardonAudit;
            }

            if (adminUserReportChannel is not null)
            {
                crashReports.OnFeedback += SendPlayerFeedback;
            }

            if (adminClientReportChannel is not null)
            {
                crashReports.OnArchive += SendCrashReportAsync;
                crashReports.OnStatusReport += SendStatusReportAsync;
                crashReports.OnErrorReport += SendErrorReportAsync;
                crashReports.OnNewError += SendNewErrorReportAsync;
            }

            await StartBot();
        }

        private async Task StartBot()
        {
            if (discordBot != null)
            {
                log.Error("Attempting to start bot when it is already started!");
                return;
            }

            DiscordBotConfiguration botConf = DiscordBotConfiguration.Get();
            if (!botConf.Enabled || botConf.BotToken.IsNullOrEmpty())
            {
                log.Info("Discord bot is not enabled");
                return;
            }

            if (botConf.BotToken.Length < 70)
            {
                log.Error("Discord bot token is invalid");
                return;
            }

            discordBot = new DiscordBotWrapper(
                chat, usernameRequests, matchmaking, sessions, accounts, logins, registrationCodes, time);
            usernameRequests.OnApproved += OnUsernameRequestApproved;
            usernameRequests.OnDeclined += OnUsernameRequestDeclined;
            await discordBot.Login(botConf);
        }

        private void OnUsernameRequestApproved(RegistrationCodeDao.RegistrationCodeEntry entry)
        {
            _ = discordBot.GrantApprovedRole(entry.DiscordUserId);
            _ = discordBot.PingUsernameRequestApproved(entry.DiscordUserId, entry.IssuedTo);
        }

        private void OnUsernameRequestDeclined(RegistrationCodeDao.RegistrationCodeEntry entry)
        {
            _ = discordBot.PingUsernameRequestDeclined(entry.DiscordUserId, entry.DeclineReason);
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            gameServerKeys.AdminAttentionNeeded -= SendAdminLogMessageAsync;
            gameReports.OnDodge -= SendAdminLogMessageAsync;
            gameReports.OnGameReport -= SendGameReport;
            gameReports.OnGameReport -= SendAdminGameReport;
            usernameRequests.OnApproved -= OnUsernameRequestApproved;
            usernameRequests.OnDeclined -= OnUsernameRequestDeclined;

            if (lobbyChannel != null)
            {
                chat.OnGlobalChatMessage -= SendGlobalChatMessage;
                chat.OnBroadcastMessage -= SendBroadcastToLobbyChannel;
            }

            if (adminChatLogChannel is not null)
            {
                chat.OnChatMessage -= SendChatMessageAudit;
            }

            if (adminActionLogChannel is not null)
            {
                admin.OnAdminAction -= SendAdminActionAudit;
                admin.OnAdminMessage -= SendAdminMessageAudit;
                admin.OnPauseQueue -= SendAdminPauseQueueAudit;
                admin.OnClearQueuePenalties -= SendAdminClearQueuePenaltyAudit;
                chat.OnBroadcastMessage -= SendBroadcastMessageAudit;
            }

            if (adminSystemReportChannel is not null)
            {
                admin.OnScheduleShutdown -= SendAdminScheduleShutdownAudit;
                queuePenalties.OnPenalty -= SendQueuePenaltyAudit;
                queuePenalties.OnPardon -= SendQueuePardonAudit;
            }

            if (adminUserReportChannel is not null)
            {
                crashReports.OnFeedback -= SendPlayerFeedback;
            }

            if (adminClientReportChannel is not null)
            {
                crashReports.OnArchive -= SendCrashReportAsync;
                crashReports.OnStatusReport -= SendStatusReportAsync;
                crashReports.OnErrorReport -= SendErrorReportAsync;
                crashReports.OnNewError -= SendNewErrorReportAsync;
            }

            await cancelTokenSource.CancelAsync();
            try
            {
                await statusLoop;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                log.Error("The server status updates on discord had stopped", e);
            }
            cancelTokenSource.Dispose();
        }

        private async Task SendServerStatusLoop(CancellationToken cancelToken)
        {
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(conf.LobbyChannelUpdatePeriodSeconds), time);
            do
            {
                await SendServerStatus();
            } while (await timer.WaitForNextTickAsync(cancelToken));
        }

        private async void SendGameReport(
            LobbyGameInfo gameInfo,
            string serverName,
            string serverVersion,
            LobbyGameSummary gameSummary)
        {
            if (gameLogChannel == null)
            {
                return;
            }

            try
            {
                if (gameSummary.GameResult != GameResult.TeamAWon
                    && gameSummary.GameResult != GameResult.TeamBWon)
                {
                    return;
                }

                await gameLogChannel.SendMessageAsync(
                    null,
                    false,
                    embeds:
                    [
                        MakeGameReportEmbed(gameInfo, serverName, serverVersion, gameSummary)
                    ],
                    "Atlas Reactor");
            }
            catch (Exception e)
            {
                log.Error("Failed to send game report to discord webhook", e);
            }
        }

        public async void SendPlayerRegistered(string code)
        {
            if (string.IsNullOrEmpty(code))
            {
                return;
            }

            try
            {
                RegistrationCodeDao.RegistrationCodeEntry entry = registrationCodes.Find(code);
                if (entry is null || entry.DiscordUserId == 0)
                {
                    return;
                }

                await (discordBot?.SendWelcomeMessage(entry) ?? Task.CompletedTask);
            }
            catch (Exception e)
            {
                log.Error("Failed to announce player registration to discord", e);
            }
        }

        private async Task SendServerStatus()
        {
            if (lobbyChannel == null || !conf.LobbyEnableServerStatus)
            {
                return;
            }

            DiscordLobbyUtils.Status status = DiscordLobbyUtils.GetStatus(sessions);
            if (conf.LobbyChannelUpdateOnChangeOnly && lastStatus.Equals(status))
            {
                return;
            }

            try
            {
                await lobbyChannel.SendMessageAsync(
                        embeds:
                        [
                            new EmbedBuilder
                            {
                                Title = DiscordLobbyUtils.BuildPlayerCountSummary(status),
                                Color = Color.Green
                            }.Build()
                        ],
                        username: "Atlas Reactor")
                    .ContinueWith(_ => lastStatus = status);
            }
            catch (Exception e)
            {
                log.Error("Failed to send status to discord webhook", e);
            }
        }

        private async void SendGlobalChatMessage(ChatNotification notification)
        {
            if (lobbyChannel == null || !conf.LobbyEnableChat)
            {
                return;
            }

            try
            {
                await lobbyChannel.SendMessageAsync(
                    notification.Text,
                    username: notification.SenderHandle);
            }
            catch (Exception e)
            {
                log.Error("Failed to send lobby chat message to discord webhook", e);
            }
        }

        private async void SendBroadcastToLobbyChannel(ChatNotification notification)
        {
            if (lobbyChannel == null || notification.RecipientHandle != null)
            {
                return;
            }

            try
            {
                await lobbyChannel.SendMessageAsync(
                    notification.Text,
                    username: "Broadcast");
            }
            catch (Exception e)
            {
                log.Error("Failed to send broadcast message to lobby discord webhook", e);
            }
        }

        private async void SendChatMessageAudit(ChatNotification notification, bool isMuted)
        {
            if (adminChatLogChannel == null || !conf.AdminEnableChatAudit)
            {
                return;
            }

            try
            {
                List<long> recipients = DiscordLobbyUtils.GetMessageRecipients(
                    notification,
                    sessions,
                    groups,
                    out string fallback,
                    out string context);
                await adminChatLogChannel.SendMessageAsync(
                    username: notification.SenderHandle,
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Title = notification.Text,
                            Description = description(
                                !recipients.IsNullOrEmpty()
                                    ? $"to {DiscordLobbyUtils.FormatMessageRecipients(notification.SenderAccountId, recipients, accounts)}"
                                    : fallback),
                            Color = DiscordLobbyUtils.GetColor(notification.ConsoleMessageType),
                            Footer = footer(isMuted ? $"MUTED ({context})" : context)
                        }.Build()
                    ],
                    threadIdOverride: conf.AdminChatAuditThreadId);
            }
            catch (Exception e)
            {
                log.Error("Failed to send audit chat message to discord webhook", e);
            }
        }

        private async void SendAdminActionAudit(long accountId, AdminComponent.AdminActionRecord record)
        {
            if (adminActionLogChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                PersistedAccountData account = accounts.GetAccount(accountId);
                await adminActionLogChannel.SendMessageAsync(
                    username: record.AdminUsername,
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Title = $"{record.ActionType} {account.Handle ?? $"#{accountId}"} for {record.Duration}",
                            Description = description(record.Description),
                            Color = DiscordUtils.GetLogColor(Level.Warn),
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error("Failed to send admin action audit message to discord webhook", e);
            }
        }

        private async void SendAdminMessageAudit(long accountId, long adminAccountId, string msg)
        {
            if (adminActionLogChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                PersistedAccountData account = accounts.GetAccount(accountId);
                await adminActionLogChannel.SendMessageAsync(
                    username: LobbyServerUtils.GetHandle(adminAccountId),
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Title = $"Admin message for {account.Handle ?? $"#{accountId}"}",
                            Description = description(msg),
                            Color = DiscordUtils.GetLogColor(Level.Warn),
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error("Failed to send admin message audit message to discord webhook", e);
            }
        }

        private async void SendAdminPauseQueueAudit(long adminAccountId, bool paused)
        {
            if (adminActionLogChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                PersistedAccountData account = accounts.GetAccount(adminAccountId);
                await adminActionLogChannel.SendMessageAsync(
                    username: account?.Handle,
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Title = paused ? "Pause queue" : "Unpause queue",
                            Color = DiscordUtils.GetLogColor(Level.Warn),
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error("Failed to send admin pause queue audit message to discord webhook", e);
            }
        }

        private async void SendAdminClearQueuePenaltyAudit(long adminAccountId, long accountId)
        {
            if (adminActionLogChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                await adminActionLogChannel.SendMessageAsync(
                    username: LobbyServerUtils.GetHandle(adminAccountId),
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Title = $"Clear queue penalty {LobbyServerUtils.GetHandle(accountId)}",
                            Color = DiscordUtils.GetLogColor(Level.Warn),
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error("Failed to send admin clear queue penalty audit message to discord webhook", e);
            }
        }

        private async void SendBroadcastMessageAudit(ChatNotification notification)
        {
            if (adminActionLogChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                string to = notification.RecipientHandle != null
                    ? $"to {notification.RecipientHandle}"
                    : "to all";
                if (notification.ConsoleMessageType == ConsoleMessageType.SystemMessage)
                {
                    to += " (chat only)";
                }
                await adminActionLogChannel.SendMessageAsync(
                    username: notification.SenderHandle ?? "Atlas Reactor",
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Title = $"Broadcast {to}",
                            Description = description(notification.Text),
                            Color = Color.Orange,
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error("Failed to send broadcast message audit to discord webhook", e);
            }
        }

        private async void SendAdminScheduleShutdownAudit(
            long adminAccountId,
            CentralServer.PendingShutdownType type)
        {
            if (adminSystemReportChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                await adminSystemReportChannel.SendMessageAsync(
                    username: LobbyServerUtils.GetHandle(adminAccountId),
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Title = $"Shutdown: {type}",
                            Color = DiscordUtils.GetLogColor(Level.Warn),
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error("Failed to send admin schedule shutdown audit message to discord webhook", e);
            }
        }

        private async void SendQueuePenaltyAudit(QueuePenaltyManager.PenaltyReport report)
        {
            if (adminSystemReportChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                string game = FormatGameForQueuePenalty(report.Game);
                await adminSystemReportChannel.SendMessageAsync(
                    username: "Atlas Reactor",
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Title = $"Queue penalty: {LobbyServerUtils.GetHandle(report.AccountId)} for {report.Duration}",
                            Description = report.LeftAgain
                                ? $"Left {game} again (still offense #{report.OffenseCount})"
                                : $"Left {game} (offense #{report.OffenseCount})",
                            Color = DiscordUtils.GetLogColor(Level.Warn),
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error("Failed to send queue penalty audit message to discord webhook", e);
            }
        }

        private async void SendQueuePardonAudit(QueuePenaltyManager.PardonReport report)
        {
            if (adminSystemReportChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                string game = FormatGameForQueuePenalty(report.Game);
                string reason = report.Reason switch
                {
                    QueuePenaltyManager.PardonReason.EveryoneLeft => $"Everyone left {game}",
                    QueuePenaltyManager.PardonReason.NoResult => $"{game} ended without a result",
                    QueuePenaltyManager.PardonReason.CameBack => $"Came back to {game} and stayed until the end",
                    QueuePenaltyManager.PardonReason.LeftNearEnd => $"Left {game} just before it ended",
                    _ => report.Reason.ToString()
                };
                await adminSystemReportChannel.SendMessageAsync(
                    username: "Atlas Reactor",
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Title = $"Queue penalty pardoned: {LobbyServerUtils.GetHandle(report.AccountId)}",
                            Description = $"{reason} ({report.OffenseCount} offenses left)",
                            Color = DiscordUtils.GetLogColor(Level.Info),
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error("Failed to send queue pardon audit message to discord webhook", e);
            }
        }

        private static string FormatGameForQueuePenalty(IMatchFacts game)
        {
            return $"{(game.IsDraft ? "Draft" : "PvP")} game {game.ProcessCode}";
        }

        private async void SendAdminGameReport(
            LobbyGameInfo gameInfo,
            string serverName,
            string serverVersion,
            LobbyGameSummary gameSummary)
        {
            if (adminSystemReportChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                if (gameSummary.GameResult == GameResult.TeamAWon
                    || gameSummary.GameResult == GameResult.TeamBWon
                    || gameInfo.GameConfig == null
                    || gameInfo.GameConfig.GameType != GameType.PvP)
                {
                    return;
                }

                PlayerGameSummary playerGameSummary = gameSummary.PlayerGameSummaryList
                    .FirstOrDefault(x => x.MatchResults != null
                                         && x.MatchResults.FriendlyStatlines != null
                                         && x.MatchResults.EnemyStatlines != null);
                string msg = null;
                if (playerGameSummary != null)
                {
                    MatchResultsStats matchResultsStats = playerGameSummary.MatchResults;
                    msg = string.Join(
                        "\n",
                        matchResultsStats.FriendlyStatlines.Select(Format)
                            .Concat(matchResultsStats.EnemyStatlines.Select(Format)));
                }

                await adminSystemReportChannel.SendMessageAsync(
                    msg,
                    false,
                    embeds:
                    [
                        MakeGameReportEmbed(gameInfo, serverName, serverVersion, gameSummary)
                    ],
                    "Atlas Reactor");
            }
            catch (Exception e)
            {
                log.Error("Failed to send admin game report to discord webhook", e);
            }

            return;

            string Format(MatchResultsStatline x)
            {
                return $"{x.AccountID} \t{x.DisplayName} \tReplacedByBot={x.HumanReplacedByBot}";
            }
        }

        private void SendAdminLogMessageAsync(string message) => _ = SendAdminLogMessage(message);

        public async Task SendAdminLogMessage(string message)
        {
            if (adminSystemReportChannel == null || !conf.AdminEnableAdminAudit)
            {
                return;
            }

            try
            {
                await adminSystemReportChannel.SendMessageAsync(message, username: "Atlas Reactor");
            }
            catch (Exception e)
            {
                log.Error("Failed to send admin log message to discord webhook", e);
            }
        }

        private void SendCrashReportAsync(long accountId, Stream archive) => _ = SendCrashReport(accountId, archive);

        public async Task SendCrashReport(long accountId, Stream archive)
        {
            if (adminClientReportChannel == null || !conf.AdminEnableUserReports)
            {
                return;
            }

            try
            {
                string handle = LobbyServerUtils.GetHandle(accountId);
                string fileName = $"Dump_{time.GetUtcNow():yyyy_MM_dd__HH_mm_ss}_{handle}.zip";
                LobbySessionInfo sessionInfo = sessions.GetSessionInfo(accountId);
                FileAttachment attachment = new FileAttachment(archive, fileName);

                await adminClientReportChannel.SendFileAsync(
                    attachment,
                    $"Report from {handle}\nSent from version {sessionInfo?.BuildVersion}\n",
                    username: "Atlas Reactor");
            }
            catch (Exception e)
            {
                log.Error($"Failed to send crash report to Discord: {e}");
            }
        }

        private void SendStatusReportAsync(long accountId, ClientStatusReport report) =>
            _ = SendStatusReport(accountId, report);

        public async Task SendStatusReport(long accountId, ClientStatusReport report)
        {
            if (adminClientReportChannel == null || !conf.AdminEnableUserReports)
            {
                return;
            }

            if (ShouldIgnoreError(report.StatusDetails, out string match))
            {
                log.Info($"Client Status Report matched \"{match}\", not sending to Discord");
                return;
            }

            try
            {
                string handle = LobbyServerUtils.GetHandle(accountId);
                LobbySessionInfo sessionInfo = sessions.GetSessionInfo(accountId);
                await adminClientReportChannel.SendMessageAsync(
                    username: "Atlas Reactor",
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Description = description(
                                $"{report.Status} report from {handle}\n"
                                + $"Device identifier: {report.DeviceIdentifier}\n"
                                + $"File date time: {report.FileDateTime}\n"
                                + $"Sent from version {sessionInfo?.BuildVersion}\n"
                                + $"Status details: {report.StatusDetails}\n"
                                + $"User message: {report.UserMessage}\n"
                            ),
                            Color = DiscordUtils.GetLogColor(
                                report.Status is ClientStatusReport.ClientStatusReportType.Crash
                                    or ClientStatusReport.ClientStatusReportType.CrashUserMessage
                                    ? Level.Fatal
                                    : Level.Warn)
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error($"Failed to send status report to Discord: {e}");
            }
        }

        private void SendErrorReportAsync(
            long accountId,
            uint stackTraceHash,
            uint count,
            string clientVersion,
            ClientErrorDao.Entry error)
            => _ = SendErrorReport(accountId, stackTraceHash, count, clientVersion, error);

        public async Task SendErrorReport(
            long accountId,
            uint stackTraceHash,
            uint count,
            string clientVersion,
            ClientErrorDao.Entry error)
        {
            if (adminClientErrorChannel == null || !conf.AdminEnableUserReports)
            {
                return;
            }

            if (error is null)
            {
                log.Info("Client Error Report with no details, not sending to Discord");
                return;
            }

            if (ShouldIgnoreError(error.LogString, out string match))
            {
                log.Info($"Client Error Report matched \"{match}\", not sending to Discord");
                return;
            }

            try
            {
                string handle = LobbyServerUtils.GetHandle(accountId);
                await adminClientErrorChannel.SendMessageAsync(
                    username: "Atlas Reactor",
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Description = description(
                                $"{handle} has encountered error `{stackTraceHash}`{
                                    (count > 1 ? $" {count} times" : "")} on version `{clientVersion}`"),
                            Color = DiscordUtils.GetLogColor(Level.Warn),
                            Footer = footer($"{error.LogString}\n{error.StackTrace}")
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error($"Failed to send error report to Discord: {e}");
            }
        }

        private void SendNewErrorReportAsync(long accountId, ClientErrorReport error) =>
            _ = SendNewErrorReport(accountId, error);

        public async Task SendNewErrorReport(long accountId, ClientErrorReport error)
        {
            if (adminClientErrorChannel == null || !conf.AdminEnableUserReports)
            {
                return;
            }

            if (ShouldIgnoreError(error.LogString, out string match))
            {
                log.Info($"Client New Error Report matched \"{match}\", not sending to Discord");
                return;
            }

            try
            {
                string handle = LobbyServerUtils.GetHandle(accountId);
                await adminClientErrorChannel.SendMessageAsync(
                    username: "Atlas Reactor",
                    text: $"New error encountered by {handle}",
                    embeds:
                    [
                        new EmbedBuilder
                        {
                            Description = description(
                                $"ID `{error.StackTraceHash}`\n{error.LogString}\n{error.StackTrace}"),
                            Color = DiscordUtils.GetLogColor(Level.Warn)
                        }.Build()
                    ]);
            }
            catch (Exception e)
            {
                log.Error($"Failed to send new error report to Discord: {e}");
            }
        }

        private Embed MakeGameReportEmbed(
            LobbyGameInfo gameInfo,
            string serverName,
            string serverVersion,
            LobbyGameSummary gameSummary)
        {
            string map = Maps.GetMapName[gameInfo.GameConfig.Map];
            string gameType = gameInfo.GameConfig.GameType.ToString();

            EmbedBuilder eb = new EmbedBuilder
            {
                Title = $"Game Result for {gameType} {map ?? gameInfo.GameConfig.Map}",
                Description = description(
                    $"{RenderGameResult(gameSummary.GameResult)} " +
                    $"{gameSummary.TeamAPoints}-{gameSummary.TeamBPoints} ({gameSummary.NumOfTurns} turns)"
                ),
                Color = gameSummary.GameResult.ToString() == "TeamAWon" ? Color.Green : Color.Red
            };

            eb.AddField("Team A", LINE, true);
            eb.AddField("│", "│", true);
            eb.AddField("Team B", LINE, true);
            eb.AddField(
                "**[ Takedowns : Deaths : Deathblows ] [ Damage : Healing : Damage Received ]**",
                LINE_LONG,
                false);

            var (teamA, teamB) = GetTeamsFromGameSummary(gameSummary);
            int n = Math.Max(teamA.Count, teamB.Count);
            for (int i = 0; i < n; i++)
            {
                GameReportAddPlayer(eb, teamA.ElementAtOrDefault(i));
                eb.AddField("│", "│", true);
                GameReportAddPlayer(eb, teamB.ElementAtOrDefault(i));
            }

            eb.Footer = footer(
                $"{serverName} - {serverVersion} - {GameUtils.GameIdString(gameInfo)} - {gameInfo.GameServerProcessCode}");
            return eb.Build();
        }

        private static string RenderGameResult(GameResult gameResult)
        {
            return gameResult switch
            {
                GameResult.TeamAWon => "Team A Won",
                GameResult.TeamBWon => "Team B Won",
                GameResult.TieGame => "Draw",
                _ => gameResult.ToString()
            };
        }

        private async void SendPlayerFeedback(long accountId, ClientFeedbackReport message)
        {
            if (adminUserReportChannel == null || !conf.AdminEnableUserReports)
            {
                return;
            }

            try
            {
                PersistedAccountData account = accounts.GetAccount(accountId);
                EmbedBuilder eb = new EmbedBuilder
                {
                    Title = $"User Report From: {account.Handle}",
                    Description = description(message.Message),
                    Color = 16711680
                };
                eb.AddField("Reason", message.Reason, true);
                if (message.ReportedPlayerHandle != null)
                {
                    eb.AddField(
                        "Reported Account",
                        $"{message.ReportedPlayerHandle} #{message.ReportedPlayerAccountId}",
                        true);
                }

                Game game = sessions.GetClientConnection(accountId)?.CurrentGame;
                if (game != null)
                {
                    eb.AddField(
                        "Game",
                        $"{game.Server?.Name} {GameUtils.GameIdString(game.GameInfo)} Turn {game.GameMetrics.CurrentTurn}",
                        true);
                }

                await adminUserReportChannel.SendMessageAsync(
                    null,
                    false,
                    embeds: [eb.Build()],
                    "Atlas Reactor",
                    threadIdOverride: conf.AdminUserReportThreadId);
            }
            catch (Exception e)
            {
                log.Error("Failed to send user report to discord webhook", e);
            }
        }

        private void GameReportAddPlayer(EmbedBuilder eb, PlayerGameSummary player)
        {
            if (player == null)
            {
                eb.AddField("-", "-", true);
                return;
            }

            string handle = "UNKNOWN";
            if (player.AccountId == 0)
            {
                handle = player.CharacterName;
            }
            else
            {
                PersistedAccountData account = accounts.GetAccount(player.AccountId);
                if (account is not null)
                {
                    handle = account.Handle;
                }
            }

            eb.AddField(
                $"{handle} ({player.CharacterName})",
                $"**[ {player.NumAssists} : {player.NumDeaths} : {player.NumKills} ] [ {player.TotalPlayerDamage} : " +
                $"{player.GetTotalHealingFromAbility() + player.TotalPlayerAbsorb} : {player.TotalPlayerDamageReceived} ]**",
                true);
        }

        private static (List<PlayerGameSummary> teamA, List<PlayerGameSummary> teamB) GetTeamsFromGameSummary(
            LobbyGameSummary gameSummary)
        {
            var players = gameSummary.PlayerGameSummaryList.Where(p => !p.IsSpectator()).ToList();
            return (players.Where(p => p.IsInTeamA()).ToList(),
                players.Where(p => !p.IsInTeamA()).ToList());
        }

        private bool ShouldIgnoreError(string error, out string match)
        {
            match = conf.ClientStatusReportBlacklist?.FirstOrDefault(error.Contains);
            return match is not null;
        }

        private const int FOOTER_MAX_LENGTH = 2048;
        private const int DESCRIPTION_MAX_LENGTH = 4096;

        private static EmbedFooterBuilder footer(String text)
        {
            return new EmbedFooterBuilder { Text = limitLength(text, FOOTER_MAX_LENGTH) };
        }

        internal static string description(string text)
        {
            return limitLength(text, DESCRIPTION_MAX_LENGTH);
        }

        private static string limitLength(string text, int length)
            => text?.Length > length ? text[..(length - 3)] + "..." : text;
    }
}