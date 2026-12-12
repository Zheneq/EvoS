using System;
using CentralServer.LobbyServer.Config;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace EvoS.Framework.DataAccess.Daos
{
    public interface MiscDao
    {
        Entry GetEntry(string Key);
        void SaveEntry(Entry entry);
        void DeleteEntry(string key);

        [BsonKnownTypes(typeof(TextEntry), typeof(TrustWarEntry), typeof(ServerMessageEntry), typeof(TournamentEntry))]
        class Entry
        {
            public required string _id;

            public string Key => _id;
        }
        
        class TextEntry : Entry
        {
            public required string Message;
        }
        
        class TrustWarEntry : Entry
        {
            public required long[] Points;
        }
        
        class ServerMessageEntry : Entry
        {
            public required ServerMessage Message;
            public required EvosServerMessageSeverity Severity;
        }

        /// <summary>The tournament the <c>Tournament</c> bot takes commands for (<c>TournamentManager</c>).</summary>
        class TournamentEntry : Entry
        {
            [BsonRepresentation(BsonType.String)]
            public required Guid TournamentId;
            public required string Name;
            public required DateTime CreatedAt;
            public ServiceTokenOwner Owner;  // the service token that created it; null for an admin's
            public long? CreatedByAccountId; // the admin who created it; null for a service's
        }
    }
}