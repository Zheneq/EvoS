using System.Reflection;
using System.Reflection.Emit;
using CentralServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Architecture;

/// <summary>
/// A class that subscribes to a lobby event in its constructor is registered as a singleton by
/// <see cref="LobbyServices.AddLobbyServices"/> (doc 12, section F), so that <see cref="LobbyServices.Activate"/>
/// creates it; otherwise it misses every event raised before something first resolves it. Lobby events are those
/// declared in <c>CentralServer</c> or <c>EvoS.Framework</c>, not the events of library objects a class creates
/// for itself. Methods of its own that the constructor calls count as the constructor; event handlers do not.
/// </summary>
public class ConstructorSubscriberTest
{
    private const BindingFlags InstanceDeclared = BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly Assembly[] LobbyAssemblies = [typeof(LobbyServices).Assembly, typeof(DB).Assembly];

    private static readonly string[] Allowed =
    [
    ];

    [Fact]
    public void ConstructorSubscribersAreSingletons()
    {
        HashSet<Type> singletons = new ServiceCollection().AddLobbyServices()
            .Where(descriptor => descriptor.Lifetime == ServiceLifetime.Singleton)
            .Select(descriptor => descriptor.ImplementationType)
            .OfType<Type>()
            .ToHashSet();

        IEnumerable<string> found = typeof(LobbyServices).Assembly.GetTypes()
            .Where(type => !singletons.Contains(type))
            .SelectMany(type => FindSubscriptions(type).Select(subscribed => $"{type.FullName} -> {subscribed}"));

        Ratchet.Check(found, Allowed);
    }

    [Fact]
    public void SeesTheManagersSubscribe()
    {
        Assert.Equal(
            ["ISessionRegistry.OnSessionEnded", "ISessionRegistry.OnSessionStarting"],
            FindSubscriptions(typeof(GroupManager)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FindsSubscriptionsInTheConstructorOnly()
    {
        Assert.Equal(
            ["ISessionRegistry.OnSessionEnded", "ISessionRegistry.OnSessionStarting"],
            FindSubscriptions(typeof(Fixture)).Order(StringComparer.Ordinal));
    }

    /// <summary>The lobby events the type's constructors subscribe to, directly or through its own methods.</summary>
    private static IEnumerable<string> FindSubscriptions(Type type)
    {
        HashSet<MethodBase> visited = [];
        Queue<MethodBase> pending = new(type.GetConstructors(InstanceDeclared));
        while (pending.TryDequeue(out MethodBase? method))
        {
            if (!visited.Add(method))
            {
                continue;
            }

            foreach ((OpCode opCode, MemberInfo member) in IlCalls.WithOpCodes(method))
            {
                if (member is not MethodBase called || opCode != OpCodes.Call && opCode != OpCodes.Callvirt)
                {
                    continue;
                }

                if (called.DeclaringType == type)
                {
                    pending.Enqueue(called);
                }
                else if (IsLobbyEventSubscription(called, type))
                {
                    yield return $"{called.DeclaringType!.Name}.{called.Name["add_".Length..]}";
                }
            }
        }
    }

    private static bool IsLobbyEventSubscription(MethodBase called, Type subscriber)
    {
        return called is { IsSpecialName: true, DeclaringType: { } declaringType }
               && called.Name.StartsWith("add_")
               && LobbyAssemblies.Contains(declaringType.Assembly)
               && !declaringType.IsAssignableFrom(subscriber);
    }

    /// <summary>Two subscriptions in the constructor, plus subscriptions that must not count.</summary>
    private class Fixture
    {
        private readonly IGroupRegistry _groups;

        public event Action? Own;

        public Fixture(ISessionRegistry sessions, IGroupRegistry groups, FileSystemWatcher watcher)
        {
            _groups = groups;
            sessions.OnSessionStarting += OnSessionStarting;
            Subscribe(sessions);
            watcher.Changed += (_, _) => { };
            Own += () => { };
        }

        public void Later() => _groups.OnGameTypeChanged += _ => { };

        public void Raise() => Own?.Invoke();

        private void Subscribe(ISessionRegistry sessions) => sessions.OnSessionEnded += _ => { };

        private void OnSessionStarting(long accountId) => _groups.OnMembersChanged += _ => { };
    }
}
