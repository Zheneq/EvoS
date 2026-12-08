using System;
using System.Threading.Tasks;
using CentralServer.Utils;

namespace CentralServer.LobbyServer.Chat;

/// <summary>
/// Every 5 seconds, expires the confirmation prompts nobody answered in time and shows the players whose wait after
/// their last prompt is over their next one (<see cref="ConfirmationPromptManager.ProcessDue"/>).
/// </summary>
public class ConfirmationPromptService(ConfirmationPromptManager prompts, TimeProvider time)
    : PeriodicService(TimeSpan.FromSeconds(5), time, logRuns: false)
{
    internal override Task RunOnceAsync()
    {
        prompts.ProcessDue();
        return Task.CompletedTask;
    }
}
