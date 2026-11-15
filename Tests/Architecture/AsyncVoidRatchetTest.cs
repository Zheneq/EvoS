using System.Reflection;
using System.Runtime.CompilerServices;
using CentralServer.LobbyServer;

namespace Tests.Architecture;

/// <summary>
/// No new <c>async void</c> in the lobby (doc 12, section F): an exception in one ends the process, and nothing
/// can wait for it. Lists every method of the <c>CentralServer</c> assembly that is <c>async</c> and returns
/// <c>void</c>. Lambdas and local functions are listed under the method they are written in.
/// </summary>
public class AsyncVoidRatchetTest
{
    private static readonly string[] Allowed =
    [
        "CentralServer.BridgeServer.Game.OnServerDisconnect",
        "CentralServer.BridgeServer.ServerManager.AddServerCore (lambda or local function)",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendAdminActionAudit",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendAdminClearQueuePenaltyAudit",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendAdminGameReport",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendAdminMessageAudit",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendAdminPauseQueueAudit",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendAdminScheduleShutdownAudit",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendBroadcastMessageAudit",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendBroadcastToLobbyChannel",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendChatMessageAudit",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendGameReport",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendGlobalChatMessage",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendPlayerFeedback",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendPlayerRegistered",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendQueuePardonAudit",
        "CentralServer.LobbyServer.Discord.DiscordManager.SendQueuePenaltyAudit",
    ];

    [Fact]
    public void NoNewAsyncVoid()
    {
        IEnumerable<string> found = typeof(LobbyServerProtocol).Assembly.GetTypes()
            .Where(type => type.DeclaringType == null)
            .SelectMany(FindAsyncVoid);

        Ratchet.Check(found, Allowed);
    }

    [Fact]
    public void FindsEveryKindOfAsyncVoid()
    {
        string[] expected =
        [
            $"{typeof(Fixture).FullName}.AsyncVoid",
            $"{typeof(Fixture).FullName}.WithLambda (lambda or local function)",
            $"{typeof(Fixture).FullName}.WithLocalFunction (lambda or local function)",
        ];

        Assert.Equal(expected, FindAsyncVoid(typeof(Fixture)).Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>The <c>async void</c> methods of the type and of the types nested in it, named after the type.</summary>
    private static IEnumerable<string> FindAsyncVoid(Type type)
    {
        return IlCalls.MethodsOf(type)
            .OfType<MethodInfo>()
            .Where(method => method.ReturnType == typeof(void) && method.IsDefined(typeof(AsyncStateMachineAttribute)))
            .Select(method => Describe(type, method));
    }

    /// <summary>
    /// Compiler-generated methods (<c>&lt;Outer&gt;b__0_0</c>, <c>&lt;Outer&gt;g__Local|0_0</c>) are named after
    /// the method they are written in. A nested type that is not compiler-generated keeps its own name.
    /// </summary>
    private static string Describe(Type type, MethodInfo method)
    {
        Type owner = method.DeclaringType!;
        while (owner.IsDefined(typeof(CompilerGeneratedAttribute)) && owner.DeclaringType != null)
        {
            owner = owner.DeclaringType;
        }

        return method.Name.StartsWith('<')
            ? $"{owner.FullName}.{method.Name[1..method.Name.IndexOf('>')]} (lambda or local function)"
            : $"{owner.FullName}.{method.Name}";
    }

    /// <summary><c>async void</c> of each kind, plus methods that must not count.</summary>
    private class Fixture
    {
        public async void AsyncVoid() => await Task.Yield();

        public Action WithLambda() => async () => await Task.Yield();

        public void WithLocalFunction()
        {
            Local();
            return;

            async void Local() => await Task.Yield();
        }

        public async Task AsyncTask() => await Task.Yield();
        public Func<Task> TaskLambda() => async () => await Task.Yield();
        public void Synchronous() { }
    }
}
