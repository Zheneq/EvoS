using System.CodeDom.Compiler;
using System.Reflection;
using System.Runtime.CompilerServices;
using CentralServer;
using EvoS.Framework.DataAccess;

namespace Tests.Architecture;

/// <summary>
/// No type is declared in another assembly's namespace (doc 12, B3): <c>EvoS.Framework</c> declares nothing under
/// <c>CentralServer</c> or <c>EvoS.DirectoryServer</c>, and <c>CentralServer</c> nothing under <c>EvoS</c>.
/// Types in the global namespace are left alone: most are protocol classes named as in the game.
/// </summary>
public class NamespaceRatchetTest
{
    private static readonly string[] AllowedInFramework =
    [
        "CentralServer.LobbyServer.Character.CharacterConfigs",
        "CentralServer.LobbyServer.Character.SkinHelper",
        "CentralServer.LobbyServer.Config.EvosServerMessageSeverity",
        "CentralServer.LobbyServer.Config.GameServerPickOrder",
        "EvoS.DirectoryServer.ARLauncher.SteamWebApiConnector",
        "EvoS.DirectoryServer.Account.AccountManager",
        "EvoS.DirectoryServer.Account.LoginManager",
        "EvoS.DirectoryServer.Character.CharacterManager",
        "EvoS.DirectoryServer.EvosAuth",
        "EvoS.DirectoryServer.Inventory.InventoryManager",
    ];

    private static readonly string[] AllowedInLobby =
    [
        "EvoS.Framework.LobbyConfiguration",
    ];

    [Fact]
    public void FrameworkDeclaresNothingUnderTheServers()
    {
        Ratchet.Check(
            FindTypesUnder(typeof(DB).Assembly, "CentralServer", "EvoS.DirectoryServer"),
            AllowedInFramework);
    }

    [Fact]
    public void LobbyDeclaresNothingUnderEvoS()
    {
        Ratchet.Check(FindTypesUnder(typeof(LobbyServices).Assembly, "EvoS"), AllowedInLobby);
    }

    [Theory]
    [InlineData("CentralServer", true)]
    [InlineData("CentralServer.LobbyServer.Config", true)]
    [InlineData("CentralServerTools", false)]
    [InlineData("Tests.CentralServer", false)]
    [InlineData(null, false)]
    public void MatchesWholeNamespaceParts(string? ns, bool expected)
    {
        Assert.Equal(expected, IsUnder(ns, "CentralServer"));
    }

    private static IEnumerable<string> FindTypesUnder(Assembly assembly, params string[] namespaces)
    {
        return assembly.GetTypes()
            .Where(type => type.DeclaringType == null
                           && !type.IsDefined(typeof(CompilerGeneratedAttribute))
                           && !type.IsDefined(typeof(GeneratedCodeAttribute))
                           && namespaces.Any(ns => IsUnder(type.Namespace, ns)))
            .Select(type => type.FullName!);
    }

    private static bool IsUnder(string? ns, string parent)
    {
        return ns == parent || ns?.StartsWith(parent + ".") == true;
    }
}
