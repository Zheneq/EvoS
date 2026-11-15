using System.Reflection;
using CentralServer;
using CentralServer.LobbyServer;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using EvoS.Framework.DataAccess;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Architecture;

/// <summary>
/// A class the container builds receives its DAOs and its clock (doc 12, section F): it does not call
/// <c>DB.Get()</c>, <c>DateTime.Now</c>/<c>UtcNow</c>, <c>DateTimeOffset.Now</c>/<c>UtcNow</c> or
/// <c>Task.Delay</c>. Covers the implementation types <see cref="LobbyServices.AddLobbyServices"/> registers and
/// every <see cref="ILobbyModule"/>, with their lambdas, async methods and nested types. Static initializers are
/// exempt: the pre-initialized <c>Instance</c>s call <c>DB.Get()</c> until the statics go (doc 12, 3f).
/// One line per class and member called.
/// </summary>
public class InjectedClassPurityTest
{
    private static readonly string[] Allowed =
    [
        "CentralServer.BridgeServer.ServerManager -> Task.Delay",
        "CentralServer.LobbyServer.Account.AccountModule -> DB.Get()",
        "CentralServer.LobbyServer.Admin.AdminModule -> DB.Get()",
        "CentralServer.LobbyServer.Character.CharacterModule -> DB.Get()",
        "CentralServer.LobbyServer.Friend.FriendModule -> DB.Get()",
        "CentralServer.LobbyServer.GameLifecycle.GameLifecycleModule -> DB.Get()",
        "CentralServer.LobbyServer.Group.GroupModule -> DB.Get()",
        "CentralServer.LobbyServer.Login.LoginModule -> DB.Get()",
        "CentralServer.LobbyServer.Login.LoginModule -> DateTime.UtcNow",
        "CentralServer.LobbyServer.Session.SessionManager -> DB.Get()",
        "CentralServer.LobbyServer.Session.SessionManager -> DateTime.Now",
        "CentralServer.LobbyServer.Session.SessionManager -> DateTime.UtcNow",
        "CentralServer.LobbyServer.Store.StoreModule -> DB.Get()",
        "CentralServer.LobbyServer.Utils.TelemetryModule -> DB.Get()",
    ];

    [Fact]
    public void InjectedClassesDoNotReachForGlobals()
    {
        IEnumerable<string> found = Subjects()
            .SelectMany(subject => FindViolations(subject).Select(called => $"{subject.FullName} -> {called}"));

        Ratchet.Check(found, Allowed);
    }

    [Fact]
    public void FindsEveryKindOfViolation()
    {
        string[] expected =
        [
            "DB.Get()",
            "DateTime.Now",
            "DateTime.UtcNow",
            "DateTimeOffset.UtcNow",
            "Task.Delay",
        ];

        Assert.Equal(expected, FindViolations(typeof(Fixture)).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CoversRegisteredClassesAndModules()
    {
        Type[] subjects = Subjects().ToArray();

        Assert.Contains(typeof(SessionManager), subjects);
        Assert.Contains(typeof(LobbyServerProtocol), subjects);
        Assert.Contains(typeof(GroupModule), subjects);
        Assert.DoesNotContain(typeof(TimeProvider), subjects);
    }

    private static IEnumerable<Type> Subjects()
    {
        // Factory and instance registrations (the DAOs, TimeProvider) have no implementation type
        IEnumerable<Type> registered = new ServiceCollection().AddLobbyServices()
            .Select(descriptor => descriptor.ImplementationType)
            .OfType<Type>();
        IEnumerable<Type> modules = typeof(ILobbyModule).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(ILobbyModule).IsAssignableFrom(type));

        return registered.Concat(modules).Distinct();
    }

    private static IEnumerable<string> FindViolations(Type subject)
    {
        return IlCalls.MethodsOf(subject)
            .Where(method => !IsStaticInitializer(method))
            .SelectMany(IlCalls.Of)
            .Select(Describe)
            .OfType<string>();
    }

    /// <summary>The static constructor, which holds the static field initializers, and the lambdas in it.</summary>
    private static bool IsStaticInitializer(MethodBase method)
    {
        return method is ConstructorInfo { IsStatic: true } || method.Name.StartsWith("<.cctor>");
    }

    private static string? Describe(MemberInfo member)
    {
        if (member is not MethodInfo method)
        {
            return null;
        }

        Type? type = method.DeclaringType;
        return method.Name switch
        {
            "Get" when type == typeof(DB) => "DB.Get()",
            "get_Now" or "get_UtcNow" when type == typeof(DateTime) || type == typeof(DateTimeOffset)
                => $"{type.Name}.{method.Name["get_".Length..]}",
            "Delay" when type == typeof(Task) => "Task.Delay",
            _ => null,
        };
    }

    /// <summary>Each violation once, plus uses that must not count.</summary>
    private class Fixture
    {
        private static readonly DateTimeOffset Started = DateTimeOffset.Now;
        private static readonly Func<DateTimeOffset> Clock = () => DateTimeOffset.Now;

        public DB Direct() => DB.Get();
        public Func<DateTime> InLambda() => () => DateTime.Now;
        public DateTime Property => DateTime.UtcNow;
        public DateTimeOffset Offset() => DateTimeOffset.UtcNow;
        public async Task InAsync() => await Task.Delay(1);

        public DateTimeOffset Injected(TimeProvider time) => time.GetUtcNow() + (Started - Clock());
    }
}
