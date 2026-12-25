using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;

namespace CentralServer.ApiServer;

/// <summary>
/// Starts and stops the API servers with the lobby. Each is a web application of its own, with a container that hands
/// out the lobby's services.
/// </summary>
/// <param name="lobby">The lobby's container</param>
public class ApiServersService(IServiceProvider lobby) : IHostedService
{
    private readonly List<WebApplication> _apps = [];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (ApiServer server in new ApiServer[] { new AdminApiServer(), new UserApiServer(), new ServiceApiServer() })
        {
            WebApplication app = await server.Start(lobby);
            if (app is not null)
            {
                _apps.Add(app);
            }
        }
    }

    // A request being served is let finish: the one that asked for the shutdown is among them
    public Task StopAsync(CancellationToken cancellationToken) => Task.WhenAll(_apps.Select(async app =>
    {
        await app.StopAsync(cancellationToken);
        await app.DisposeAsync();
    }));
}
