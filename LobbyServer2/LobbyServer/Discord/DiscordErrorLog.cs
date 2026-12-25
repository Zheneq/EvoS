using System;
using System.Threading.Tasks;
using Discord;
using log4net.Core;

namespace CentralServer.LobbyServer.Discord;

/// <summary>Sends log lines to the admin error log channel, or the admin channel without one.</summary>
public class DiscordErrorLog
{
    private readonly DiscordConfiguration _conf;
    private readonly DiscordClientWrapper _channel;

    public DiscordErrorLog(DiscordConfiguration conf)
    {
        _conf = conf;
        if (conf.Enabled && conf.AdminEnableLog)
        {
            _channel = DiscordClientWrapper.Create("admin error log", conf.AdminErrorLogChannel, conf)
                       ?? DiscordClientWrapper.Create("admin", conf.AdminChannel, conf);
        }
    }

    public async Task Send(Level severity, string msg)
    {
        if (_channel is null)
        {
            return;
        }

        try
        {
            await _channel.SendMessageAsync(
                username: "Atlas Reactor",
                embeds:
                [
                    new EmbedBuilder
                    {
                        Description = DiscordManager.description(msg),
                        Color = DiscordUtils.GetLogColor(severity)
                    }.Build()
                ],
                threadIdOverride: _conf.AdminLogThreadId);
        }
        catch (Exception e)
        {
            // Not logged: it would come back here
            Console.WriteLine($"Failed to send log to Discord: {e}");
        }
    }
}
