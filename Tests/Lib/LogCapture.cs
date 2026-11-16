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
    public List<LoggingEvent> ErrorsAbout(params long[] accountIds) =>
        _appender.GetEvents()
            .Where(e => e.Level >= Level.Error && accountIds.Any(id => e.RenderedMessage.Contains(id.ToString())))
            .ToList();

    public void Dispose()
    {
        _root.RemoveAppender(_appender);
    }
}
