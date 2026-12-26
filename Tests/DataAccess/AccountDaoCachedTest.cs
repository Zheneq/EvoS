using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Tests.Lib;

namespace Tests.DataAccess;

/// <summary>Tests for <see cref="AccountDaoCached"/>, over a <see cref="CopyingAccountStore"/>.</summary>
public class AccountDaoCachedTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly CopyingAccountStore _store = new();
    private readonly AccountDao _accounts;
    private readonly long _accountId = TestIds.Next();

    public AccountDaoCachedTest()
    {
        _accounts = new AccountDaoCached(_store);
        _store.CreateAccount(new PersistedAccountData
        {
            AccountId = _accountId,
            CharacterData = new Dictionary<CharacterType, PersistedCharacterData>
            {
                { CharacterType.Archer, new PersistedCharacterData(CharacterType.Archer) },
                { CharacterType.Blaster, new PersistedCharacterData(CharacterType.Blaster) },
            },
        });
    }

    private PersistedAccountData Stored => _store.GetAccount(_accountId)!;

    // An account that is not cached is loaded by two threads, one of which saves a change while the other's load is
    // still going: the change is neither missing from the cache nor undone by the next save
    [Fact]
    public async Task SlowLoad_DoesNotReplaceANewerAccount()
    {
        using ManualResetEventSlim loading = new();
        using ManualResetEventSlim finishLoading = new();
        int reads = 0;
        _store.OnRead = () =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                loading.Set();
                finishLoading.Wait(Timeout);
            }
        };

        Task slowLoad = Task.Run(() => _accounts.GetAccount(_accountId));
        Assert.True(loading.Wait(Timeout));
        Task change = Task.Run(() =>
            _accounts.Update(_accountId, AccountParts.Admin, account => account.AdminComponent.Locked = true));
        // Either waits for the load, or saves meanwhile
        await Task.WhenAny(change, Task.Delay(200));
        finishLoading.Set();
        await Task.WhenAll(slowLoad, change).WaitAsync(Timeout);

        Assert.True(_accounts.GetAccount(_accountId).AdminComponent.Locked);
        _accounts.Update(_accountId, AccountParts.Admin, account => account.AdminComponent.Muted = true);
        Assert.True(Stored.AdminComponent.Locked);
    }

    [Fact]
    public void Update_SavesAndLeavesEarlierReadersAlone()
    {
        PersistedAccountData before = _accounts.GetAccount(_accountId);

        PersistedAccountData after = _accounts.Update(
            _accountId, AccountParts.Social, account => account.SocialComponent.Block(5));

        Assert.False(before.SocialComponent.IsBlocked(5));
        Assert.True(after.SocialComponent.IsBlocked(5));
        Assert.Same(after, _accounts.GetAccount(_accountId));
        Assert.True(Stored.SocialComponent.IsBlocked(5));
        // What it did not name is shared, not copied
        Assert.Same(before.AccountComponent, after.AccountComponent);
        Assert.Same(before.CharacterData, after.CharacterData);
    }

    [Fact]
    public void Update_Character_OnlyThatOneCopied()
    {
        PersistedAccountData before = _accounts.GetAccount(_accountId);

        PersistedAccountData after = _accounts.Update(
            _accountId,
            AccountParts.None,
            account => account.CharacterData[CharacterType.Archer].CharacterComponent.LastSelectedLoadout = 7,
            CharacterType.Archer);

        Assert.NotEqual(7, before.CharacterData[CharacterType.Archer].CharacterComponent.LastSelectedLoadout);
        Assert.Equal(7, after.CharacterData[CharacterType.Archer].CharacterComponent.LastSelectedLoadout);
        Assert.Equal(7, Stored.CharacterData[CharacterType.Archer].CharacterComponent.LastSelectedLoadout);
        Assert.Same(before.CharacterData[CharacterType.Blaster], after.CharacterData[CharacterType.Blaster]);
    }

    // Everything the database keeps, what the client is never sent included
    [Fact]
    public void Update_KeepsTheRestOfThePart()
    {
        _accounts.Update(_accountId, AccountParts.Social, account =>
        {
            account.SocialComponent.Block(5);
            account.SocialComponent.AddIncomingFriendRequest(6);
        });

        PersistedAccountData after = _accounts.Update(
            _accountId, AccountParts.Social, account => account.SocialComponent.AddOutgoingFriendRequest(7));

        Assert.Equal([5L], after.SocialComponent.GetBlockedAccounts());
        Assert.Equal([6L], after.SocialComponent.GetIncomingFriendRequests());
        Assert.Equal([7L], after.SocialComponent.GetOutgoingFriendRequests());
    }

    [Fact]
    public void Update_SaveFails_NothingChanges()
    {
        PersistedAccountData before = _accounts.GetAccount(_accountId);
        _store.OnSave = () => throw new InvalidOperationException("no database (test)");

        Assert.Throws<InvalidOperationException>(() =>
            _accounts.Update(_accountId, AccountParts.Admin, account => account.AdminComponent.Locked = true));

        Assert.Same(before, _accounts.GetAccount(_accountId));
        Assert.False(before.AdminComponent.Locked);
        Assert.False(Stored.AdminComponent.Locked);
    }

    [Fact]
    public void TryUpdate_ChangeRefused_NothingSaved()
    {
        PersistedAccountData before = _accounts.GetAccount(_accountId);

        bool changed = _accounts.TryUpdate(
            _accountId,
            AccountParts.Admin,
            account =>
            {
                account.AdminComponent.Locked = true;
                return false;
            },
            out PersistedAccountData after);

        Assert.False(changed);
        Assert.Same(before, after);
        Assert.False(after.AdminComponent.Locked);
        Assert.Equal(0, _store.Saves);
    }

#if DEBUG
    [Fact]
    public void Update_UndeclaredPart_Throws()
    {
        AssertUndeclared(nameof(PersistedAccountData.SocialComponent), () =>
            _accounts.Update(_accountId, AccountParts.Bank, account => account.SocialComponent.Block(5)));
    }

    [Fact]
    public void Update_UndeclaredCharacter_Throws()
    {
        AssertUndeclared(nameof(PersistedAccountData.CharacterData), () =>
            _accounts.Update(
                _accountId,
                AccountParts.None,
                account => account.CharacterData[CharacterType.Blaster].CharacterComponent.LastSelectedLoadout = 7,
                CharacterType.Archer));
    }

    // No part saves it
    [Fact]
    public void Update_TopLevelField_Throws()
    {
        AssertUndeclared(nameof(PersistedAccountData.Handle), () =>
            _accounts.Update(_accountId, AccountParts.Account, account => account.Handle = "Other#1"));
    }

    [Fact]
    public void TryUpdate_UndeclaredPart_ThrowsEvenIfRefused()
    {
        AssertUndeclared(nameof(PersistedAccountData.AdminComponent), () =>
            _accounts.TryUpdate(
                _accountId,
                AccountParts.Account,
                account =>
                {
                    account.AdminComponent.Locked = true;
                    return false;
                },
                out _));
    }

    private void AssertUndeclared(string changed, Action update)
    {
        InvalidOperationException e = Assert.Throws<InvalidOperationException>(update);
        Assert.Contains($"also changed {changed}:", e.Message);
        Assert.Equal(0, _store.Saves);
    }
#endif

    [Fact]
    public void Update_UnknownAccount_Null()
    {
        Assert.Null(_accounts.Update(TestIds.Next(), AccountParts.Admin, _ => Assert.Fail("there is no account")));
    }

    // Changes of one part, and of different parts, by several threads at once: none is lost
    [Fact]
    public void ParallelUpdates_AllKept()
    {
        Parallel.For(1, 201, i =>
        {
            if (i % 2 == 0)
            {
                _accounts.Update(_accountId, AccountParts.Social, account => account.SocialComponent.Block(i));
            }
            else
            {
                _accounts.Update(_accountId, AccountParts.Account, account => account.AccountComponent.UnlockedTitleIDs.Add(i));
            }
        });

        foreach (PersistedAccountData account in new[] { _accounts.GetAccount(_accountId), Stored })
        {
            Assert.Equal(100, account.SocialComponent.GetBlockedAccounts().Count);
            Assert.Equal(100, account.AccountComponent.UnlockedTitleIDs.Distinct().Count());
        }
    }
}
