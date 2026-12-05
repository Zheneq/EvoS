using System;
using System.Collections.Generic;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace EvoS.Framework.DataAccess.Daos;

/// <summary>What a service token may do on the service API: each scope opens the routes of one feature.</summary>
public enum ServiceScope
{
    LobbyStatus, // the lobby's status: online players, queues, game servers, games
    Players,     // player lookups by handle or account id
}

public enum ServiceTokenStatus
{
    Active,
    Expired,
    Revoked,
}

public interface ServiceTokenDao
{
    public ServiceToken Find(string id);

    /// <summary>Every token, the expired and revoked ones included, newest first.</summary>
    public List<ServiceToken> FindAll();

    public void Insert(ServiceToken token);

    /// <summary>Marks the token revoked. False if there is no such token or it is revoked already.</summary>
    public bool Revoke(string id, DateTime revokedAt, long revokedByAccountId);

    /// <summary>
    /// Gives the token a new secret and expiry if it still has <paramref name="currentSecret"/> and is not revoked, in
    /// one write: of two renewals with the same secret, one fails. False if it did nothing.
    /// </summary>
    public bool Renew(string id, string currentSecret, string newSecret, DateTime renewedAt, DateTime expiresAt);

    public class ServiceToken
    {
        [BsonId]
        public required string Id;
        public required string Name;
        public string Description;
        // Random, the token's own. With ServiceApiKey it keys the signature of the token's JWT, so replacing it at a
        // renewal invalidates every JWT signed before.
        public required string Secret;
        [BsonRepresentation(BsonType.String)]
        public required List<ServiceScope> Scopes;
        // Whether the token may renew itself
        public required bool Renewable;
        // How long the token lasts from its creation, and from each renewal
        public required int LifetimeDays;
        public required DateTime CreatedAt;
        public required long CreatedByAccountId;
        public DateTime? RenewedAt;
        public required DateTime ExpiresAt;
        public DateTime? RevokedAt;
        public long? RevokedByAccountId;

        public ServiceTokenStatus GetStatus(DateTime now)
        {
            return RevokedAt is not null ? ServiceTokenStatus.Revoked
                : now >= ExpiresAt ? ServiceTokenStatus.Expired
                : ServiceTokenStatus.Active;
        }

        internal ServiceToken Copy()
        {
            ServiceToken copy = (ServiceToken)MemberwiseClone();
            copy.Scopes = [..Scopes];
            return copy;
        }
    }
}
