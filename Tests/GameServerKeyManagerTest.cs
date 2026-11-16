using CentralServer.BridgeServer;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.Extensions.Time.Testing;
using Tests.Lib;

namespace Tests;

/// <summary>
/// Tests for <see cref="GameServerKeyManager"/>, each on an instance of its own over a <see cref="FakeServerPool"/>, an
/// in-memory key store and a fake clock, recording the messages for the admins.
/// </summary>
public class GameServerKeyManagerTest
{
    private const string PinnedAddress = "203.0.113.7";
    private const string OtherAddress = "198.51.100.9";

    private readonly FakeServerPool _pool = new();
    private readonly GameServerKeyDao _dao = DB.CreateInMemory().GameServerKeyDao;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly List<string> _adminMessages = [];
    private readonly GameServerKeyManager _keys;

    public GameServerKeyManagerTest()
    {
        _keys = new GameServerKeyManager(_pool, _dao, _time);
        _keys.AdminAttentionNeeded += _adminMessages.Add;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private GameServerKeyStatus Connect(string fingerprint, string actualAddress) =>
        _keys.RegisterConnection(fingerprint, "pk", "10.0.0.1:6060", actualAddress, "build", "server");

    private string SeedApprovedAt(string actualAddress)
    {
        string fingerprint = Seed(GameServerKeyStatus.Approved);
        GameServerKeyDao.GameServerKey key = _dao.Find(fingerprint);
        key.ApprovedActualAddress = actualAddress;
        _dao.Save(key);
        return fingerprint;
    }

    [Fact]
    public void RegisterConnection_NewKey_PendingAtTheClocksTimeAndAdminsTold()
    {
        string fingerprint = "new-" + Guid.NewGuid();

        Assert.Equal(GameServerKeyStatus.Pending, Connect(fingerprint, PinnedAddress));

        GameServerKeyDao.GameServerKey key = _dao.Find(fingerprint);
        Assert.Equal(Now, key.FirstSeenAt);
        Assert.Equal(Now, key.LastConnectedAt);
        Assert.Contains(fingerprint, Assert.Single(_adminMessages));
    }

    [Fact]
    public void RegisterConnection_ApprovedKeyFromItsAddress_ApprovedAndNoMessage()
    {
        string fingerprint = SeedApprovedAt(PinnedAddress);
        _time.Advance(TimeSpan.FromHours(1));

        Assert.Equal(GameServerKeyStatus.Approved, Connect(fingerprint, PinnedAddress));

        Assert.Equal(Now, _dao.Find(fingerprint).LastConnectedAt);
        Assert.Empty(_adminMessages);
    }

    [Fact]
    public void RegisterConnection_ApprovedKeyFromAnotherAddress_HeldPendingAndAdminsTold()
    {
        string fingerprint = SeedApprovedAt(PinnedAddress);

        Assert.Equal(GameServerKeyStatus.Pending, Connect(fingerprint, OtherAddress));

        string message = Assert.Single(_adminMessages);
        Assert.Contains(PinnedAddress, message);
        Assert.Contains(OtherAddress, message);
    }

    [Fact]
    public void Approve_AtTheClocksTime()
    {
        string fingerprint = Seed(GameServerKeyStatus.Pending);
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.True(_keys.Approve(fingerprint, adminAccountId: 1));

        Assert.Equal(Now, _dao.Find(fingerprint).ApprovedAt);
    }

    [Fact]
    public void IsKeyInUse_AnotherServerInThePoolUsesIt_True()
    {
        _pool.OtherServerHasFingerprint = true;

        Assert.True(_keys.IsKeyInUse(Seed(GameServerKeyStatus.Approved), "proc"));
    }

    [Fact]
    public void Reject_DisconnectsTheServersOnTheKey()
    {
        string fingerprint = Seed(GameServerKeyStatus.Approved);

        Assert.True(_keys.Reject(fingerprint, adminAccountId: 1));

        Assert.Equal([fingerprint], _pool.DisconnectedFingerprints);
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
