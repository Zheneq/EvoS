using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;

namespace Tests.Lib;

/// <summary>
/// Records what is logged while it is open, from every thread. Test classes run in parallel, so look only for
/// events that name something unique to the test, such as account ids from <see cref="TestIds"/>.
/// </summary>
public sealed class LogCapture : IDisposable
{
    private readonly MemoryAppender _appender = new();
    private readonly Logger _root = ((Hierarchy)LogManager.GetRepository()).Root;

    public LogCapture()
    {
        _root.AddAppender(_appender);
    }

    /// <summary>
    /// The events at error level or above that mention any of the accounts (by id, which a handle made by
    /// <see cref="TestAccountHelper.MakeAccount"/> contains)
    /// </summary>
    public List<LoggingEvent> ErrorsAbout(params long[] accountIds) => About(Level.Error, accountIds);

    /// <summary>Every event at error level or above, from every class: filter by something unique to the test.</summary>
    public List<LoggingEvent> Errors() => _appender.GetEvents().Where(e => e.Level >= Level.Error).ToList();

    /// <summary>As <see cref="ErrorsAbout"/>, from warning level up.</summary>
    public List<LoggingEvent> WarningsAbout(params long[] accountIds) => About(Level.Warn, accountIds);

    /// <summary>The events at any level that mention <paramref name="text"/>, such as a GUID the test made.</summary>
    public List<LoggingEvent> Mentioning(string text) =>
        _appender.GetEvents().Where(e => e.RenderedMessage!.Contains(text)).ToList();

    private List<LoggingEvent> About(Level minimum, long[] accountIds) =>
        _appender.GetEvents()
            .Where(e => e.Level >= minimum && accountIds.Any(id => e.RenderedMessage!.Contains(id.ToString())))
            .ToList();

    public void Dispose()
    {
        _root.RemoveAppender(_appender);
    }
}
