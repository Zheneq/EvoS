using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using EvoS.Framework;
using EvoS.Framework.DataAccess.Daos;
using log4net;

namespace CentralServer.BridgeServer
{
    /// <summary>What a game server connection asks of the key store while it registers.</summary>
    public interface IGameServerKeys
    {
        bool IsKeyInUse(string fingerprint, string processCode);

        GameServerKeyStatus RegisterConnection(
            string fingerprint,
            string publicKey,
            string connectionAddress,
            string actualAddress,
            string buildVersion,
            string reportedName);

        void AddPending(string fingerprint, IGameServerConnection connection);

        void RemovePending(IGameServerConnection connection);
    }

    /// <summary>
    /// Owns the persisted game-server key store (approve/decline/revoke) and the in-memory registry
    /// of connections held open while awaiting admin approval. See <see cref="BridgeServerProtocol"/>
    /// for the handshake that feeds this manager.
    /// </summary>
    public class GameServerKeyManager(IServerPool servers, GameServerKeyDao keys, TimeProvider time) : IGameServerKeys
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(GameServerKeyManager));

        private readonly ConcurrentDictionary<IGameServerConnection, string> Pending = new();

        /// <summary>
        /// Raised with a message for the admins when a key needs their attention: a new server awaits approval, or an
        /// approved key connected from another address and is held pending again. Discord posts it to the admin log.
        /// </summary>
        public event Action<string> AdminAttentionNeeded;

        /// <summary>
        /// Strict one-connection-per-key: a key identifies a single server. Returns true if another
        /// connection is already using this key (awaiting approval, or live in the pool under a
        /// different process code). A same-process-code reconnection is allowed (handled by ServerManager).
        /// </summary>
        public bool IsKeyInUse(string fingerprint, string processCode)
        {
            foreach (string pendingFingerprint in Pending.Values)
            {
                if (pendingFingerprint == fingerprint)
                {
                    return true;
                }
            }
            return servers.HasOtherServerWithFingerprint(fingerprint, processCode);
        }

        /// <summary>
        /// True if an approved key is connecting from a source address other than the one it was pinned
        /// to at approval — i.e. the server "moved". Used to re-pend the key for admin review.
        /// </summary>
        public static bool IsAddressMismatch(GameServerKeyDao.GameServerKey key, string actualAddress)
        {
            return key.Status == GameServerKeyStatus.Approved
                   && key.ApprovedActualAddress != null
                   && !string.Equals(key.ApprovedActualAddress, actualAddress);
        }

        /// <summary>
        /// Records a connecting server's key (creating a Pending record on first sight) and returns the
        /// effective status the caller should act on. An approved key connecting from an unexpected source
        /// address is re-pended for admin re-approval. In dev mode, pending keys are auto-approved.
        /// </summary>
        public GameServerKeyStatus RegisterConnection(
            string fingerprint,
            string publicKey,
            string connectionAddress,
            string actualAddress,
            string buildVersion,
            string reportedName)
        {
            GameServerKeyDao.GameServerKey key = keys.Find(fingerprint);
            bool isNew = key == null;
            if (isNew)
            {
                key = new GameServerKeyDao.GameServerKey
                {
                    Fingerprint = fingerprint,
                    PublicKey = publicKey,
                    Status = GameServerKeyStatus.Pending,
                    FirstSeenAt = time.GetUtcNow().UtcDateTime,
                };
            }

            key.LastConnectedAt = time.GetUtcNow().UtcDateTime;
            key.LastConnectionAddress = connectionAddress;
            key.LastActualAddress = actualAddress;
            key.LastBuildVersion = buildVersion;
            key.LastName = reportedName;

            bool movedAddress = IsAddressMismatch(key, actualAddress);
            string pinnedActualAddress = key.ApprovedActualAddress;
            if (movedAddress)
            {
                log.Warn($"Approved game server key {fingerprint} connected from unexpected address " +
                         $"{actualAddress} (pinned {pinnedActualAddress}); re-pending for admin approval");
                key.Status = GameServerKeyStatus.Pending;
                key.ApprovedAt = null;
                key.ApprovedByAccountId = null;
            }

            if (EvosConfiguration.GetDevMode() && key.Status == GameServerKeyStatus.Pending)
            {
                log.Warn($"Dev mode: auto-approving game server key {fingerprint}");
                key.Status = GameServerKeyStatus.Approved;
                key.ApprovedAt = time.GetUtcNow().UtcDateTime;
                key.ApprovedActualAddress = actualAddress;
            }

            keys.Save(key);

            if (isNew && key.Status == GameServerKeyStatus.Pending)
            {
                log.Info($"New game server key pending approval: {fingerprint} ({connectionAddress})");
                AdminAttentionNeeded?.Invoke(
                    $"A new game server is awaiting approval: `{fingerprint}` ({connectionAddress}). Approve it in the admin panel.");
            }
            else if (movedAddress && key.Status == GameServerKeyStatus.Pending)
            {
                AdminAttentionNeeded?.Invoke(
                    $"Approved game server key `{fingerprint}` connected from a NEW source address " +
                    $"({pinnedActualAddress} -> {actualAddress}) and was held pending re-approval. Verify this is expected before approving.");
            }

            return key.Status;
        }

        public void AddPending(string fingerprint, IGameServerConnection connection)
        {
            Pending[connection] = fingerprint;
        }

        public void RemovePending(IGameServerConnection connection)
        {
            Pending.TryRemove(connection, out _);
        }

        // Atomically removes and returns all connections currently pending on the given key.
        // Strict mode keeps this to at most one, but revocation still sweeps defensively.
        private List<IGameServerConnection> TakePendingFor(string fingerprint)
        {
            List<IGameServerConnection> taken = new List<IGameServerConnection>();
            foreach (KeyValuePair<IGameServerConnection, string> entry in Pending)
            {
                if (entry.Value == fingerprint && Pending.TryRemove(entry.Key, out _))
                {
                    taken.Add(entry.Key);
                }
            }
            return taken;
        }

        public List<GameServerKeyDao.GameServerKey> GetAll()
        {
            return keys.FindAll();
        }

        /// <summary>Approves a key. If a server is currently held pending on this key, it goes live immediately.</summary>
        public bool Approve(string fingerprint, long adminAccountId)
        {
            GameServerKeyDao.GameServerKey key = keys.Find(fingerprint);
            if (key == null)
            {
                return false;
            }

            key.Status = GameServerKeyStatus.Approved;
            key.ApprovedAt = time.GetUtcNow().UtcDateTime;
            key.ApprovedByAccountId = adminAccountId;
            // Pin the key to the source address it is currently connecting from; a later connection from
            // a different address will re-pend it for review.
            key.ApprovedActualAddress = key.LastActualAddress;
            keys.Save(key);
            log.Info($"Game server key {fingerprint} approved by {adminAccountId}");

            foreach (IGameServerConnection connection in TakePendingFor(fingerprint))
            {
                if (connection.IsConnected)
                {
                    connection.CompleteRegistration();
                }
            }
            return true;
        }

        /// <summary>
        /// Declines a pending key or revokes an approved one. Closes a held-pending connection and
        /// disconnects any live server currently using this key.
        /// </summary>
        public bool Reject(string fingerprint, long adminAccountId)
        {
            GameServerKeyDao.GameServerKey key = keys.Find(fingerprint);
            if (key == null)
            {
                return false;
            }

            bool wasApproved = key.Status == GameServerKeyStatus.Approved;
            key.Status = wasApproved ? GameServerKeyStatus.Revoked : GameServerKeyStatus.Declined;
            keys.Save(key);
            log.Info($"Game server key {fingerprint} {(wasApproved ? "revoked" : "declined")} by {adminAccountId}");

            foreach (IGameServerConnection connection in TakePendingFor(fingerprint))
            {
                if (connection.IsConnected)
                {
                    connection.RejectRegistration();
                }
            }
            servers.DisconnectByFingerprint(fingerprint);
            return true;
        }
    }
}
