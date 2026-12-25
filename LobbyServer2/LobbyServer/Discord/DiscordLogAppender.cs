using System;
using System.Threading;
using EvoS.Framework;
using log4net.Appender;
using log4net.Core;

namespace CentralServer.LobbyServer.Discord
{
    public class DiscordLogAppender: AppenderSkeleton
    {
        // Its own channel, not DiscordManager's: log4net creates the appender, and errors are logged before there is a
        // container. Created on the first error, once the configuration can be read, and tried again if that fails.
        private readonly Lazy<DiscordErrorLog> _errorLog = new(
            () => new DiscordErrorLog(LobbyConfiguration.GetDiscordConfiguration()),
            LazyThreadSafetyMode.PublicationOnly);

        protected override void Append(LoggingEvent loggingEvent)
        {
            _ = _errorLog.Value.Send(loggingEvent.Level, RenderLoggingEvent(loggingEvent));
        }
    }
}