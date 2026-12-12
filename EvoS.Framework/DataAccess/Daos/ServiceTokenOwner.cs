#nullable enable
using MongoDB.Bson.Serialization.Attributes;

namespace EvoS.Framework.DataAccess.Daos;

/// <summary>
/// The service token something was created with on the service API: a match event, a map pick/ban session or a
/// tournament. It is the token's: on that API only the token sees and runs it. Admins see and run everything. Stored
/// within what it owns, with no id of its own.
/// </summary>
[BsonNoId]
public record ServiceTokenOwner(string Id, string Name);
