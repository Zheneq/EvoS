using System.Reflection;
using CentralServer.LobbyServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;

namespace Tests.Architecture;

/// <summary>
/// Accounts are shared by every thread and change only in what is passed to <c>AccountDao.Update</c> or
/// <c>TryUpdate</c> (doc 12, section F). Lists the methods that set a property of an account class, or call a method
/// that changes one, in their own body rather than in a lambda. Changes of fields and of collections
/// (<c>UnlockedTitleIDs.Add</c>) are not seen: those are on the reviewer.
/// </summary>
public class AccountChangeRatchetTest
{
    private static readonly Type[] AccountTypes =
    [
        typeof(PersistedAccountData), typeof(AccountComponent), typeof(AdminComponent), typeof(BankComponent),
        typeof(CurrencyWallet), typeof(SocialComponent), typeof(ExperienceComponent), typeof(EloValues), typeof(EloDatum),
        typeof(PersistedCharacterData), typeof(CharacterComponent), typeof(CharacterLoadout), typeof(QueuePenalties),
    ];

    private static readonly string[] ChangingPrefixes =
        ["set_", "Add", "Apply", "Block", "Change", "Record", "Remove", "Reset", "Set", "Unblock", "Unlock", "Update"];

    // They build a new account or part, change a copy of their own, or are passed to TryUpdate themselves
    private static readonly string[] Allowed =
    [
        "CentralServer.LobbyServer.Character.CharacterModule.ApplyCharacterDataUpdate",
        "EvoS.DirectoryServer.Account.AccountManager.CreateAccount",
        "EvoS.DirectoryServer.Account.AccountManager.CreateBankComponent",
        "EvoS.DirectoryServer.Account.AccountManager.GetAccountComponent",
        "EvoS.DirectoryServer.Character.CharacterManager.GetCharacterComponent",
        "EvoS.DirectoryServer.Character.CharacterManager.GetPersistedCharacterData",
        "EvoS.DirectoryServer.DirectoryServer.ApplyAccountDataPatches",
        "EvoS.DirectoryServer.DirectoryServer.EnsureCharacterWithDefaultLoadout",
        "EvoS.Framework.DataAccess.AccountCopy.Of",
        "EvoS.Framework.DataAccess.AccountCopy.Undeclared",
        "EvoS.Framework.DataAccess.Daos.AccountDaoCached.TryUpdate",
    ];

    [Fact]
    public void AccountsChangeOnlyThroughUpdate()
    {
        IEnumerable<Type> types = typeof(LobbyServerProtocol).Assembly.GetTypes()
            .Concat(typeof(EvoS.DirectoryServer.DirectoryServer).Assembly.GetTypes())
            .Concat(typeof(DB).Assembly.GetTypes().Where(type => !AccountTypes.Contains(type)
                && type.Namespace?.StartsWith("EvoS.Framework.Network") != true));

        Ratchet.Check(types.SelectMany(FindChanges), Allowed);
    }

    [Fact]
    public void FindsChangesOutsideLambdas()
    {
        Assert.Equal(
            [$"{typeof(Fixture).FullName}.CallsAMethod", $"{typeof(Fixture).FullName}.SetsAProperty"],
            FindChanges(typeof(Fixture)).Order(StringComparer.Ordinal));
    }

    private static IEnumerable<string> FindChanges(Type type)
    {
        return type.GetMethods(IlCalls.Declared)
            .Concat<MethodBase>(type.GetConstructors(IlCalls.Declared))
            .Where(method => !method.Name.Contains(">b__"))
            .Where(method => IlCalls.Of(method)
                .OfType<MethodInfo>()
                .Any(called => AccountTypes.Contains(called.DeclaringType)
                               && ChangingPrefixes.Any(prefix => called.Name.StartsWith(prefix, StringComparison.Ordinal))))
            .Select(method => $"{type.FullName}.{method.Name}");
    }

    private class Fixture
    {
        public void SetsAProperty(PersistedAccountData account) => account.AccountComponent.SelectedTitleID = 1;
        public void CallsAMethod(PersistedAccountData account) => account.SocialComponent.Block(1);
        public int Reads(PersistedAccountData account) => account.AccountComponent.SelectedTitleID;
        public Action<PersistedAccountData> InALambda() => account => account.AccountComponent.SelectedTitleID = 1;
    }
}
