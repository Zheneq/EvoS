using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;
using Tests.Lib;

namespace Tests.DataAccess;

/// <summary>Tests for <see cref="AccountDaoCached"/>, over a store that keeps copies, as the database does.</summary>
public class AccountDaoCachedTest
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly CopyingStore _store = new();
    private readonly AccountDaoCached _accounts;
    private readonly long _accountId = TestIds.Next();

    public AccountDaoCachedTest()
    {
        _accounts = new AccountDaoCached(_store);
        _store.CreateAccount(new PersistedAccountData { AccountId = _accountId, Handle = "old" });
    }

    // An account that is not cached is loaded by two threads, one of which saves a change while the other's load is
    // still going: the change is neither missing from the cache nor undone by the next save
    [Fact]
    public async Task SlowLoad_DoesNotReplaceANewerAccount()
    {
        using ManualResetEventSlim loading = new();
        using ManualResetEventSlim finishLoading = new();
        _store.OnFirstRead = () =>
        {
            loading.Set();
            finishLoading.Wait(Timeout);
        };

        Task slowLoad = Task.Run(() => _accounts.GetAccount(_accountId));
        Assert.True(loading.Wait(Timeout));
        Task change = Task.Run(() =>
        {
            PersistedAccountData account = _accounts.GetAccount(_accountId);
            account.Handle = "new";
            _accounts.UpdateAccount(account);
        });
        // Either waits for the load, or saves meanwhile
        await Task.WhenAny(change, Task.Delay(200));
        finishLoading.Set();
        await Task.WhenAll(slowLoad, change).WaitAsync(Timeout);

        Assert.Equal("new", _accounts.GetAccount(_accountId).Handle);
        _accounts.UpdateAccount(_accounts.GetAccount(_accountId));
        Assert.Equal("new", _store.GetAccount(_accountId).Handle);
    }

    private sealed class CopyingStore : AccountDao
    {
        private PersistedAccountData _account = new();
        private int _reads;

        // Runs in the first read, once it has read
        public Action OnFirstRead { get; set; } = delegate { };

        public PersistedAccountData GetAccount(long accountId)
        {
            PersistedAccountData copy = (PersistedAccountData)_account.Clone();
            if (Interlocked.Increment(ref _reads) == 1)
            {
                OnFirstRead();
            }
            return copy;
        }

        public void CreateAccount(PersistedAccountData data) => UpdateAccount(data);

        public void UpdateAccount(PersistedAccountData data) => _account = (PersistedAccountData)data.Clone();
    }
}
