using System;
using System.Collections.Generic;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.WebSocket;
using LobbyGameClientMessages;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

public class TelemetryModuleTest : EvosTest
{
    private readonly TestLobby _lobby = new();

    public TelemetryModuleTest(ITestOutputHelper output) : base(output)
    {
    }

    private (TelemetryModule module, RecordingClientConnection conn, CapturingRegistry registry)
        MakeModule(long accountId)
    {
        var conn = _lobby.Connect(accountId);
        var module = _lobby.TelemetryModule(conn);
        var registry = new CapturingRegistry();
        module.Register(registry);
        return (module, conn, registry);
    }

    // --- CrashReportArchiveNameRequest ---

    [Fact]
    public void CrashReportArchiveName_NoSession_ReturnsFailed()
    {
        // No session registered in SessionManager (the test default).
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModule(accountId);

        registry.Dispatch(new CrashReportArchiveNameRequest { RequestId = 1 });

        // Exactly one response, with Success = false.
        Assert.Single(conn.Sent);
        var response = Assert.IsType<CrashReportArchiveNameResponse>(conn.Sent[0]);
        Assert.False(response.Success);
    }

    // --- ClientFeedbackReport ---

    [Fact]
    public void ClientFeedbackReport_NoCurrentGame_SavesFeedback()
    {
        // CurrentGame defaults to null on RecordingClientConnection.
        // DiscordManager.SendPlayerFeedback early-returns when no Discord channel is configured
        // — safe in tests.
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModule(accountId);

        var message = new ClientFeedbackReport
        {
            Message = "test feedback",
            Reason = ClientFeedbackReport.FeedbackReason.Bug,
            ReportedPlayerAccountId = 0,
            ReportedPlayerHandle = null
        };

        // Must not throw.
        var exception = Record.Exception(() => registry.Dispatch(message));
        Assert.Null(exception);

        UserFeedbackDao.UserFeedback saved = Assert.Single(DB.Get().UserFeedbackDao.Get(accountId));
        Assert.Equal("test feedback", saved.message);
        Assert.Equal(ClientFeedbackReport.FeedbackReason.Bug, saved.reason);
    }

    // --- ClientErrorReport and ClientErrorSummary ---

    [Fact]
    public void ClientErrorReport_AndClientErrorSummary_DoNotThrow()
    {
        // ProcessClientErrorSummary for an unknown hash routes an ErrorReportSummaryRequest
        // through ClientNotifier — the account is offline in tests, so a no-op.
        // We assert no-throw only (simpler than joining [Collection("ClientNotifierSeam")]).
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModule(accountId);

        var errorReport = new ClientErrorReport
        {
            StackTraceHash = 0xABC123,
            LogString = "NullReferenceException",
            StackTrace = "at Foo.Bar()",
            Time = 1.0f
        };

        var errorSummary = new ClientErrorSummary
        {
            ReportCount = new Dictionary<uint, uint> { { 0xABC123, 3 } }
        };

        var exception1 = Record.Exception(() => registry.Dispatch(errorReport));
        var exception2 = Record.Exception(() => registry.Dispatch(errorSummary));

        Assert.Null(exception1);
        Assert.Null(exception2);
    }

    // --- ClientPerformanceReport and UIActionNotification ---

    [Fact]
    public void ClientPerformanceReport_AndUIActionNotification_DoNotThrow()
    {
        long accountId = TestIds.Next();
        var (_, conn, registry) = MakeModule(accountId);

        var exception1 = Record.Exception(() =>
            registry.Dispatch(new ClientPerformanceReport()));
        var exception2 = Record.Exception(() =>
            registry.Dispatch(new UIActionNotification()));

        Assert.Null(exception1);
        Assert.Null(exception2);
    }
}
