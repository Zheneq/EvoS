using CentralServer.BridgeServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;

namespace Tests;

/// <summary>
/// Tests for <see cref="GameServerKeyManager"/>, each on an instance of its own over an empty server pool and an
/// in-memory key store.
/// </summary>
public class GameServerKeyManagerTest
{
    private readonly GameServerKeyDao _dao = DB.CreateInMemory().GameServerKeyDao;
    private readonly GameServerKeyManager _keys;

    public GameServerKeyManagerTest()
    {
        _keys = new GameServerKeyManager(new ServerManager(), _dao, TimeProvider.System);
    }

    private sealed class FakeConnection : IGameServerConnection
    {
        public bool IsConnected { get; set; } = true;
        public int Completed { get; private set; }
        public int Rejected { get; private set; }
        public void CompleteRegistration() => Completed++;
        public void RejectRegistration() => Rejected++;
    }

    private string Seed(GameServerKeyStatus status)
    {
        string fingerprint = "mgr-" + Guid.NewGuid();
        _dao.Save(new GameServerKeyDao.GameServerKey
        {
            Fingerprint = fingerprint,
            PublicKey = "pk",
            Status = status,
            FirstSeenAt = DateTime.UtcNow,
        });
        return fingerprint;
    }

    [Fact]
    public void ApproveCompletesHeldPendingConnection()
    {
        string fp = Seed(GameServerKeyStatus.Pending);
        FakeConnection conn = new FakeConnection();
        _keys.AddPending(fp, conn);

        Assert.True(_keys.Approve(fp, adminAccountId: 1));

        Assert.Equal(1, conn.Completed);
        Assert.Equal(0, conn.Rejected);
        Assert.Equal(GameServerKeyStatus.Approved, _dao.Find(fp).Status);
        // No longer counts as in use after it is taken out of the pending set.
        Assert.False(_keys.IsKeyInUse(fp, "proc"));
    }

    [Fact]
    public void DeclineRejectsHeldPendingConnection()
    {
        string fp = Seed(GameServerKeyStatus.Pending);
        FakeConnection conn = new FakeConnection();
        _keys.AddPending(fp, conn);

        Assert.True(_keys.Reject(fp, adminAccountId: 1));

        Assert.Equal(1, conn.Rejected);
        Assert.Equal(0, conn.Completed);
        Assert.Equal(GameServerKeyStatus.Declined, _dao.Find(fp).Status);
    }

    [Fact]
    public void RevokeApprovedKeyMarksRevoked()
    {
        string fp = Seed(GameServerKeyStatus.Approved);

        Assert.True(_keys.Reject(fp, adminAccountId: 1));

        Assert.Equal(GameServerKeyStatus.Revoked, _dao.Find(fp).Status);
    }

    [Fact]
    public void ApproveUnknownKeyReturnsFalse()
    {
        Assert.False(_keys.Approve("missing-" + Guid.NewGuid(), adminAccountId: 1));
    }

    [Fact]
    public void StrictModeReportsKeyInUseWhilePendingThenFreeAfterRemoval()
    {
        string fp = "inuse-" + Guid.NewGuid();
        FakeConnection conn = new FakeConnection();

        Assert.False(_keys.IsKeyInUse(fp, "proc-1"));

        _keys.AddPending(fp, conn);
        // A second connection with the same key is reported in-use regardless of its process code.
        Assert.True(_keys.IsKeyInUse(fp, "proc-1"));
        Assert.True(_keys.IsKeyInUse(fp, "proc-2"));

        _keys.RemovePending(conn);
        Assert.False(_keys.IsKeyInUse(fp, "proc-1"));
    }

    [Fact]
    public void ApprovePinsToLastActualAddress()
    {
        string fp = Seed(GameServerKeyStatus.Pending);
        GameServerKeyDao.GameServerKey key = _dao.Find(fp);
        key.LastActualAddress = "203.0.113.7";
        _dao.Save(key);

        _keys.Approve(fp, adminAccountId: 1);

        Assert.Equal("203.0.113.7", _dao.Find(fp).ApprovedActualAddress);
    }

    [Fact]
    public void AddressMismatchDetectedOnlyForMovedApprovedKey()
    {
        GameServerKeyDao.GameServerKey approvedHere = new GameServerKeyDao.GameServerKey
        {
            Fingerprint = "x", PublicKey = "pk", Status = GameServerKeyStatus.Approved,
            FirstSeenAt = DateTime.UtcNow, ApprovedActualAddress = "203.0.113.7",
        };

        Assert.True(GameServerKeyManager.IsAddressMismatch(approvedHere, "198.51.100.9"));  // moved
        Assert.False(GameServerKeyManager.IsAddressMismatch(approvedHere, "203.0.113.7")); // same source

        // Not-yet-pinned approved key (e.g. legacy) is not treated as a mismatch.
        approvedHere.ApprovedActualAddress = null;
        Assert.False(GameServerKeyManager.IsAddressMismatch(approvedHere, "198.51.100.9"));

        // A pending key is never an address mismatch.
        GameServerKeyDao.GameServerKey pending = new GameServerKeyDao.GameServerKey
        {
            Fingerprint = "y", PublicKey = "pk", Status = GameServerKeyStatus.Pending,
            FirstSeenAt = DateTime.UtcNow, ApprovedActualAddress = "203.0.113.7",
        };
        Assert.False(GameServerKeyManager.IsAddressMismatch(pending, "198.51.100.9"));
    }

    [Fact]
    public void ApproveDoesNotCompleteDisconnectedConnection()
    {
        string fp = Seed(GameServerKeyStatus.Pending);
        FakeConnection conn = new FakeConnection { IsConnected = false };
        _keys.AddPending(fp, conn);

        _keys.Approve(fp, adminAccountId: 1);

        Assert.Equal(0, conn.Completed);
        Assert.False(_keys.IsKeyInUse(fp, "proc"));
    }
}
