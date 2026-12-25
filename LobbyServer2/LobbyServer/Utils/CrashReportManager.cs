using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using LobbyGameClientMessages;
using log4net;

namespace CentralServer.LobbyServer.Utils;

/// <summary>
/// What clients report: crash archives, status and error reports, and players' feedback. Raises an event for each, which
/// Discord listens to.
/// </summary>
public class CrashReportManager(
    ISessionRegistry sessions,
    IClientNotifier notifier,
    ClientErrorDao clientErrors,
    ClientErrorReportDao clientErrorReports,
    UserFeedbackDao userFeedback,
    TimeProvider time)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(CrashReportManager));
    
    private readonly Dictionary<long, Guid> PendingCrashReportGuids = new();

    public event Action<long, Stream> OnArchive = delegate {};
    public event Action<long, ClientStatusReport> OnStatusReport = delegate {};
    public event Action<long, uint, uint, string, ClientErrorDao.Entry> OnErrorReport = delegate {};
    public event Action<long, ClientErrorReport> OnNewError = delegate {};
    public event Action<long, ClientFeedbackReport> OnFeedback = delegate {};

    public Guid Add(long accountId)
    {
        Guid guid = Guid.NewGuid();
        PendingCrashReportGuids[accountId] = guid;
        return guid;
    }

    public long Pop(Guid guid)
    {
        long accountId = PendingCrashReportGuids.FirstOrDefault(e => e.Value == guid).Key;
        PendingCrashReportGuids.Remove(accountId);
        return accountId;
    }

    public void ProcessArchive(long accountId, Stream archive)
    {
        OnArchive(accountId, archive);
    }

    public void ProcessClientStatusReport(long accountId, ClientStatusReport report)
    {
        OnStatusReport(accountId, report);
    }

    // error summary reporting mode (LobbyStatusNotification.ErrorReportRate > 0)
    public void ProcessClientErrorSummary(long accountId, ClientErrorSummary summary)
    {
        foreach (var (stackTraceHash, errorCount) in summary.ReportCount)
        {
            ClientErrorDao.Entry entry = clientErrors.GetEntry(stackTraceHash);
            if (entry is null)
            {
                // request details on errors we've never seen
                notifier.Send(accountId, new ErrorReportSummaryRequest { CrashReportHash = stackTraceHash });
            }

            HandleErrorOccurrence(accountId, stackTraceHash, errorCount, entry);
        }
    }

    // asap error reporting mode (LobbyStatusNotification.ErrorReportRate = 0)
    public void ProcessClientErrorReport(long accountId, ClientErrorReport report)
    {
        ClientErrorDao.Entry entry = clientErrors.GetEntry(report.StackTraceHash);
        if (entry is null)
        {
            HandleNewError(accountId, report);
        }
        
        HandleErrorOccurrence(accountId, report.StackTraceHash, 1, entry);
    }

    public void ProcessErrorReportSummaryResponse(long accountId, ErrorReportSummaryResponse response)
    {
        ClientErrorDao.Entry entry = clientErrors.GetEntry(response.ClientErrorReport.StackTraceHash);
        if (entry is not null)
        {
            log.Warn($"Client {LobbyServerUtils.GetHandleForLog(accountId)} sent us an error {
                response.ClientErrorReport.StackTraceHash} summary that we already have");
            return;
        }
        
        HandleNewError(accountId, response.ClientErrorReport);
    }

    // context: the game the player is in, if any
    public void ProcessFeedback(long accountId, ClientFeedbackReport report, string context)
    {
        userFeedback.Save(new UserFeedbackDao.UserFeedback(accountId, report, context));
        OnFeedback(accountId, report);
    }

    private void HandleNewError(long accountId, ClientErrorReport report)
    {
        clientErrors.SaveEntry(ClientErrorDao.Entry.Of(report));
        OnNewError(accountId, report);
    }

    private void HandleErrorOccurrence(
        long accountId,
        uint stackTraceHash,
        uint errorCount,
        ClientErrorDao.Entry entry)
    {
        string clientVersion = sessions.GetSessionInfo(accountId)?.BuildVersion ?? "";
        clientErrorReports.SaveEntry(new ClientErrorReportDao.Entry
        {
            AccountId = accountId,
            StackTraceHash = stackTraceHash,
            Time = time.GetUtcNow().UtcDateTime,
            Count = errorCount,
            Version = clientVersion
        });
        OnErrorReport(accountId, stackTraceHash, errorCount, clientVersion, entry);
    }
}