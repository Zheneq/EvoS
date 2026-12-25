using CentralServer.LobbyServer.Utils;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using LobbyGameClientMessages;
using Tests.Lib;
using Xunit.Abstractions;

namespace Tests;

/// <summary>Tests for <see cref="CrashReportManager"/>, on sessions and stores of the test's own.</summary>
public class CrashReportManagerTest : EvosTest
{
    private const uint Hash = 0xABC123;

    private readonly FakeSessionRegistry _sessions = new();
    private readonly RecordingClientNotifier _notifier = new();
    private readonly DB _db = DB.CreateInMemory();
    private readonly CrashReportManager _reports;
    private readonly long _player = TestIds.Next();
    private readonly List<string> _raised = [];

    public CrashReportManagerTest(ITestOutputHelper output) : base(output)
    {
        _reports = new CrashReportManager(
            _sessions, _notifier, _db.ClientErrorDao, _db.ClientErrorReportDao, _db.UserFeedbackDao, TimeProvider.System);
        _reports.OnNewError += (_, error) => _raised.Add($"new {error.LogString}");
        _reports.OnErrorReport += (_, _, count, _, error) => _raised.Add($"{count} of {error?.LogString ?? "unknown"}");
        _reports.OnFeedback += (_, report) => _raised.Add($"feedback {report.Message}");
    }

    private static ClientErrorReport Error => new() { StackTraceHash = Hash, LogString = "NRE", StackTrace = "at Foo" };

    // The summary has only the error's hash, so the client is asked for the rest, once
    [Fact]
    public void ErrorSummary_UnknownError_AsksForItsDetails()
    {
        ClientErrorSummary summary = new() { ReportCount = new Dictionary<uint, uint> { { Hash, 3 } } };

        _reports.ProcessClientErrorSummary(_player, summary);

        (long to, var message) = Assert.Single(_notifier.Sent);
        Assert.Equal(_player, to);
        Assert.Equal(Hash, Assert.IsType<ErrorReportSummaryRequest>(message).CrashReportHash);

        _reports.ProcessErrorReportSummaryResponse(_player, new ErrorReportSummaryResponse { ClientErrorReport = Error });
        _reports.ProcessClientErrorSummary(_player, summary);

        Assert.Single(_notifier.Sent);
        Assert.Equal(["3 of unknown", "new NRE", "3 of NRE"], _raised);
    }

    [Fact]
    public void CrashArchive_TakenOnce()
    {
        Guid guid = _reports.Add(_player);

        Assert.Equal(_player, _reports.Pop(guid));
        Assert.Equal(0, _reports.Pop(guid));
    }

    [Fact]
    public void Feedback_SavedAndRaised()
    {
        _reports.ProcessFeedback(_player, new ClientFeedbackReport { Message = "too many bots" }, "game 1");

        UserFeedbackDao.UserFeedback saved = Assert.Single(_db.UserFeedbackDao.Get(_player));
        Assert.Equal(("too many bots", "game 1"), (saved.message, saved.context));
        Assert.Equal(["feedback too many bots"], _raised);
    }
}
