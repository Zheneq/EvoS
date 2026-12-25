using CentralServer.LobbyServer.Session;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using LobbyGameClientMessages;
using log4net;
using static EvoS.Framework.Misc.GameUtils;

namespace CentralServer.LobbyServer.Utils;

public class TelemetryModule : ILobbyModule
{
    private static readonly ILog log = LogManager.GetLogger(typeof(TelemetryModule));
    private readonly IClientConnection _conn;
    private readonly ISessionRegistry _sessionRegistry;
    private readonly CrashReportManager _crashReports;

    public TelemetryModule(IClientConnection conn, ISessionRegistry sessionRegistry, CrashReportManager crashReports)
    {
        _conn = conn;
        _sessionRegistry = sessionRegistry;
        _crashReports = crashReports;
    }

    public void Register(IHandlerRegistry registry)
    {
        registry.Register<UIActionNotification>(HandleUIActionNotification);
        registry.Register<CrashReportArchiveNameRequest>(HandleCrashReportArchiveNameRequest);
        registry.Register<ClientStatusReport>(HandleClientStatusReport);
        registry.Register<ClientErrorSummary>(HandleClientErrorSummary);
        registry.Register<ClientErrorReport>(HandleClientErrorReport);
        registry.Register<ErrorReportSummaryResponse>(HandleErrorReportSummaryResponse);
        registry.Register<ClientFeedbackReport>(HandleClientFeedbackReport);
        registry.Register<ClientPerformanceReport>(HandleClientPerformanceReport);
    }

    private void HandleUIActionNotification(UIActionNotification notify)
    {
    }

    private void HandleCrashReportArchiveNameRequest(CrashReportArchiveNameRequest request)
    {
        CrashReportArchiveNameResponse response = new CrashReportArchiveNameResponse
        {
            Success = false,
            ResponseId = request.RequestId
        };

        LobbySessionInfo sessionInfo = _sessionRegistry.GetSessionInfo(_conn.AccountId);
        if (sessionInfo is not null)
        {
            BuildVersionInfo info = sessionInfo.BuildVersionInfo;
            if (info.IsPatched)
            {
                response.Success = true;
                response.ArchiveName = _crashReports.Add(_conn.AccountId).ToString();
            }
        }
        _conn.Send(response);
    }

    private void HandleClientStatusReport(ClientStatusReport msg)
    {
        string shortDetails = msg.StatusDetails != null ? msg.StatusDetails.Split('\n', 2)[0] : "";
        log.Info($"ClientStatusReport {msg.Status}: {shortDetails} ({msg.UserMessage})");
        _crashReports.ProcessClientStatusReport(_conn.AccountId, msg);
    }

    private void HandleClientErrorSummary(ClientErrorSummary msg)
    {
        foreach (var (key, count) in msg.ReportCount)
        {
            log.Info($"ClientErrorSummary {key}: {count}");
        }
        _crashReports.ProcessClientErrorSummary(_conn.AccountId, msg);
    }

    private void HandleClientErrorReport(ClientErrorReport msg)
    {
        log.Info($"ClientErrorReport {msg.StackTraceHash}: {msg.LogString} {msg.StackTrace} {msg.Time}");
        _crashReports.ProcessClientErrorReport(_conn.AccountId, msg);
    }

    private void HandleErrorReportSummaryResponse(ErrorReportSummaryResponse response)
    {
        log.Info($"ErrorReportSummaryResponse {response.ClientErrorReport.StackTraceHash}: {
            response.ClientErrorReport.LogString} {response.ClientErrorReport.StackTrace
            } {response.ClientErrorReport.Time}");
        _crashReports.ProcessErrorReportSummaryResponse(_conn.AccountId, response);
    }

    private void HandleClientFeedbackReport(ClientFeedbackReport message)
    {
        string context = _conn.CurrentGame is not null ? GameIdString(_conn.CurrentGame.GameInfo) : "";
        if (message.ReportedPlayerAccountId == 0 && message.ReportedPlayerHandle is not null)
        {
            message.ReportedPlayerAccountId = LobbyServerUtils.ResolveAccountId(message.ReportedPlayerHandle);
        }
        _crashReports.ProcessFeedback(_conn.AccountId, message, context);
    }

    private void HandleClientPerformanceReport(ClientPerformanceReport msg)
    {
        log.Info($"ClientPerformanceReport {msg.PerformanceInfo}");
    }
}
