using System.CodeDom.Compiler;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using CentralServer.LobbyServer;
using log4net;
using Prometheus;

namespace Tests.Architecture;

/// <summary>
/// No new static singletons and no new static state in the lobby (doc 12, section F). Lists every static field
/// of the <c>CentralServer</c> assembly, except constants, loggers, Prometheus metrics and readonly fields of
/// immutable types, and every static <c>Instance</c>, <c>Get()</c> or <c>GetInstance()</c>. Auto-properties
/// and field-like events are listed under their own names.
/// </summary>
public class StaticStateRatchetTest
{
    private const BindingFlags StaticDeclared = BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly string[] SingletonNames = ["Instance", "Get", "GetInstance"];

    private static readonly string[] Allowed =
    [
        "CentralServer.ApiServer.AdminController.DefaultMapPool",
        "CentralServer.ApiServer.AdminController.OnAdminClearQueuePenalty",
        "CentralServer.ApiServer.AdminController.OnAdminPauseQueue",
        "CentralServer.ApiServer.AdminController.OnAdminScheduleShutdown",
        "CentralServer.ApiServer.StatusController+Player.BotPlayer",
        "CentralServer.ApiServer.UserApiServer.SERVER_MESSAGE_FALLBACK",
        "CentralServer.BridgeServer.BridgeMessageSerializer.BridgeMessageTypes",
        "CentralServer.BridgeServer.DraftController.DraftPhases",
        "CentralServer.BridgeServer.Game.characterSelectionLock",
        "CentralServer.BridgeServer.GameManager.GameTypesForStats",
        "CentralServer.BridgeServer.GameManager.Instance",
        "CentralServer.BridgeServer.ServerManager.Instance",
        "CentralServer.CentralServer._app",
        "CentralServer.CentralServer._appRunTask",
        "CentralServer.LobbyServer.AdminManager.Get()",
        "CentralServer.LobbyServer.AdminManager._instance",
        "CentralServer.LobbyServer.Chat.ChatManager.Get()",
        "CentralServer.LobbyServer.Chat.ChatManager._instance",
        "CentralServer.LobbyServer.CustomGames.CustomGameManager.Enabled",
        "CentralServer.LobbyServer.CustomGames.CustomGameManager.Games",
        "CentralServer.LobbyServer.CustomGames.CustomGameManager.GamesByCode",
        "CentralServer.LobbyServer.CustomGames.CustomGameManager.Invites",
        "CentralServer.LobbyServer.CustomGames.CustomGameManager.Subscribers",
        "CentralServer.LobbyServer.CustomGames.CustomGameMessages.GameAlreadyLaunched",
        "CentralServer.LobbyServer.CustomGames.CustomGameMessages.GameInvite",
        "CentralServer.LobbyServer.CustomGames.CustomGameMessages.GameNoLongerAvailable",
        "CentralServer.LobbyServer.CustomGames.CustomGameMessages.NotInAGame",
        "CentralServer.LobbyServer.Discord.DiscordBotConfiguration.Config",
        "CentralServer.LobbyServer.Discord.DiscordBotConfiguration.Get()",
        "CentralServer.LobbyServer.Discord.DiscordBotWrapper.discordConfig",
        "CentralServer.LobbyServer.Discord.DiscordManager.Get()",
        "CentralServer.LobbyServer.Discord.DiscordManager.NO_STATUS",
        "CentralServer.LobbyServer.Discord.DiscordManager._instance",
        "CentralServer.LobbyServer.Friend.FriendManager.PendingUpdate",
        "CentralServer.LobbyServer.Friend.FriendManager.StatusMap",
        "CentralServer.LobbyServer.Gamemode.GameModeManager.AsymmetricConfigFiles",
        "CentralServer.LobbyServer.Gamemode.GameModeManager.ConfigFiles",
        "CentralServer.LobbyServer.Gamemode.GameModeManager.LocalizedNameToBans",
        "CentralServer.LobbyServer.Group.GroupManager.Instance",
        "CentralServer.LobbyServer.Group.GroupMessages.AlreadyTheLeader",
        "CentralServer.LobbyServer.Group.GroupMessages.CantInviteYourself",
        "CentralServer.LobbyServer.Group.GroupMessages.CantJoinIfInGroup",
        "CentralServer.LobbyServer.Group.GroupMessages.FailedToJoinGroupCantInviteActiveOpponent",
        "CentralServer.LobbyServer.Group.GroupMessages.FailedToJoinGroupCantJoinIfInGroup",
        "CentralServer.LobbyServer.Group.GroupMessages.FailedToJoinGroupCreatorOffline",
        "CentralServer.LobbyServer.Group.GroupMessages.FailedToJoinGroupIsFull",
        "CentralServer.LobbyServer.Group.GroupMessages.FailedToJoinUnknownError",
        "CentralServer.LobbyServer.Group.GroupMessages.GroupDisbanded",
        "CentralServer.LobbyServer.Group.GroupMessages.LeaderLoggedOff",
        "CentralServer.LobbyServer.Group.GroupMessages.LeaderRejectedSuggestion",
        "CentralServer.LobbyServer.Group.GroupMessages.NotInGroupMember",
        "CentralServer.LobbyServer.Group.GroupMessages.NotTheLeader",
        "CentralServer.LobbyServer.Login.LoginModule.CachedPatchNotes",
        "CentralServer.LobbyServer.Matchmaking.Elo.EloLock",
        "CentralServer.LobbyServer.Matchmaking.MatchmakingManager.Instance",
        "CentralServer.LobbyServer.Matchmaking.MatchmakingQueue.LabelNames",
        "CentralServer.LobbyServer.Matchmaking.QueuePenaltyManager.Instance",
        "CentralServer.LobbyServer.Matchmaking.QueuePriorityManager.Instance",
        "CentralServer.LobbyServer.Practice.PracticeGame.SubTypes",
        "CentralServer.LobbyServer.ProtocolPatcher.Mapping",
        "CentralServer.LobbyServer.Session.ClientNotifier.Ambient",
        "CentralServer.LobbyServer.Session.ClientNotifier.Get()",
        "CentralServer.LobbyServer.Session.ClientNotifier._instance",
        "CentralServer.LobbyServer.Session.SessionManager.Instance",
        "CentralServer.LobbyServer.Session.SessionTicketData.algorithm",
        "CentralServer.LobbyServer.Stats.StatsApi.Get()",
        "CentralServer.LobbyServer.Stats.StatsApi._instance",
        "CentralServer.LobbyServer.Stats.StatsApi.client",
        "CentralServer.LobbyServer.TrustWar.TrustWarManager.RibbonToFaction",
        "CentralServer.LobbyServer.TrustWar.TrustWarManager._lock",
        "CentralServer.LobbyServer.Tutorial.TutorialGame.SubTypes",
        "CentralServer.LobbyServer.Utils.AccoladeBadges.BadgeGroups",
        "CentralServer.LobbyServer.Utils.AccoladeBadges.GameResultBadges",
        "CentralServer.LobbyServer.Utils.CrashReportManager.OnArchive",
        "CentralServer.LobbyServer.Utils.CrashReportManager.OnErrorReport",
        "CentralServer.LobbyServer.Utils.CrashReportManager.OnNewError",
        "CentralServer.LobbyServer.Utils.CrashReportManager.OnStatusReport",
        "CentralServer.LobbyServer.Utils.CrashReportManager.PendingCrashReportGuids",
        "CentralServer.LobbyServer.Utils.ReloadableConfig.All",
        "CentralServer.LobbyServer.Utils.ReloadableConfig.RegistryLock",
        "CentralServer.Proxy.ProxyConfiguration.GetInstance()",
        "CentralServer.Proxy.ProxyConfiguration.Instance",
        "CentralServer.Proxy.ProxyPatcher.Mapping",
        "CentralServer.WebSocketBehaviorBase`1.Connections",
        "EvoS.Framework.LobbyConfiguration.GetInstance()",
        "EvoS.Framework.LobbyConfiguration.Instance",
    ];

    [Fact]
    public void NoNewStaticState()
    {
        IEnumerable<string> found = typeof(LobbyServerProtocol).Assembly.GetTypes()
            .Where(type => !type.IsDefined(typeof(CompilerGeneratedAttribute))
                           && !type.IsDefined(typeof(GeneratedCodeAttribute)))
            .SelectMany(type => FindStaticState(type).Select(member => $"{type.FullName}.{member}"));

        Ratchet.Check(found, Allowed);
    }

    [Fact]
    public void FindsEveryKindOfStaticState()
    {
        string[] expected =
        [
            "Array",
            "Collection",
            "Counter",
            "Event",
            "Flag",
            "Get()",
            "GetInstance()",
            "Instance",
            "Lock",
            "Mutable",
            "MutableElements",
            "ReadonlyCollection",
        ];

        Assert.Equal(expected, FindStaticState(typeof(Fixture)).Distinct().Order(StringComparer.Ordinal));
    }

    private static IEnumerable<string> FindStaticState(Type type)
    {
        foreach (PropertyInfo property in type.GetProperties(StaticDeclared))
        {
            if (SingletonNames.Contains(property.Name))
            {
                yield return property.Name;
            }
        }

        foreach (MethodInfo method in type.GetMethods(StaticDeclared))
        {
            if (SingletonNames.Contains(method.Name) && method.GetParameters().Length == 0
                                                     && method.ReturnType != typeof(void))
            {
                yield return $"{method.Name}()";
            }
        }

        foreach (FieldInfo field in type.GetFields(StaticDeclared))
        {
            if (!IsExempt(field))
            {
                yield return MemberName(field);
            }
        }
    }

    private static bool IsExempt(FieldInfo field)
    {
        Type type = field.FieldType;
        return field.IsLiteral
               || typeof(ILog).IsAssignableFrom(type)
               || typeof(Collector).IsAssignableFrom(type)
               || field.IsInitOnly && IsImmutable(type);
    }

    private static bool IsImmutable(Type type)
    {
        return type.IsPrimitive
               || type.IsEnum
               || type == typeof(string)
               || type == typeof(decimal)
               || type == typeof(DateTime)
               || type == typeof(TimeSpan)
               || type == typeof(Guid)
               || type == typeof(Regex)
               || typeof(Delegate).IsAssignableFrom(type)
               || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>)
                                     && IsImmutable(type.GetGenericArguments()[0]);
    }

    /// <summary>The property's name for an auto-property's backing field (<c>&lt;Name&gt;k__BackingField</c>).</summary>
    private static string MemberName(FieldInfo field)
    {
        return field.Name.StartsWith('<') ? field.Name[1..field.Name.IndexOf('>')] : field.Name;
    }

    /// <summary>Static state of each kind, plus members that must not count.</summary>
    private class Fixture
    {
        public static Fixture Instance { get; } = new();
        public static Fixture Get() => Instance;
        public static object GetInstance() => Instance;
        public static List<int> Collection = [];
        public static readonly Dictionary<int, int> ReadonlyCollection = [];
        public static readonly int[] Array = [];
        public static int Counter;
        public static bool Flag { get; set; }
        public static event Action? Event;
        public static readonly object Lock = new();
        public static readonly StringBuilder Mutable = new();
        public static readonly ImmutableArray<StringBuilder> MutableElements = [];

        public const int Constant = 1;
        public static readonly ILog? Log = null;
        public static readonly Gauge? Metric = null;
        public static readonly string Text = "";
        public static readonly TimeSpan Delay = TimeSpan.Zero;
        public static readonly DayOfWeek Day = DayOfWeek.Monday;
        public static readonly Regex Pattern = new("x");
        public static readonly Action Handler = () => { };
        public static readonly ImmutableArray<TimeSpan> Schedule = [];
        public static int Computed => Counter;
        public static Fixture Create() => new();
        public Dictionary<int, int> InstanceField = [];

        public static void Raise() => Event?.Invoke();
    }
}
