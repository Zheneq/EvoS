#nullable enable
using System;
using System.Collections.Generic;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace EvoS.Framework.DataAccess.Daos;

public enum ConfirmationPromptState
{
    Pending,   // waiting for the player's answer
    Confirmed, // the player answered yes
    Declined,  // the player answered no
    Cancelled, // called off before the player answered
    Expired,   // not answered in time
}

/// <summary>
/// Yes/no questions put to players by the lobby's <c>Confirm</c> chat bot. A prompt is pending until the player
/// answers it, it is cancelled or it expires. Then it is finished, and it is deleted <see cref="FinishedLifetime"/>
/// later.
/// </summary>
public interface ConfirmationPromptDao
{
    /// <summary>
    /// How long a finished prompt is kept. The Mongo DAO's TTL index has it, and an index of other options on the same
    /// field fails the start: changing it needs that index dropped.
    /// </summary>
    public static readonly TimeSpan FinishedLifetime = TimeSpan.FromDays(1);

    /// <summary>The prompt; null if there is none, which a finished one is once it is deleted.</summary>
    public ConfirmationPrompt? Find(Guid id);

    /// <summary>The player's pending prompts, oldest first.</summary>
    public List<ConfirmationPrompt> FindPending(long accountId);

    /// <summary>The pending prompts whose time is up at <paramref name="now"/>, oldest first.</summary>
    public List<ConfirmationPrompt> FindExpired(DateTime now);

    /// <summary>
    /// The pending prompts and the ones that finished at or after <paramref name="finishedSince"/>, newest first.
    /// </summary>
    /// <param name="ownerId">Only the ones of the service token with that id (<see cref="ConfirmationPrompt.Owner"/>);
    /// null for every prompt</param>
    public List<ConfirmationPrompt> FindRecent(DateTime finishedSince, string? ownerId);

    /// <summary>How many prompts of the service token with that id are pending.</summary>
    public int CountPending(string ownerId);

    public void Insert(ConfirmationPrompt prompt);

    /// <summary>
    /// Finishes the prompt in <paramref name="state"/> if it is pending, in one write: of an answer and a
    /// cancellation, one fails. False if it did nothing: there is no such prompt, or it is finished already.
    /// </summary>
    public bool Finish(Guid id, ConfirmationPromptState state, DateTime finishedAt);

    public class ConfirmationPrompt
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public required Guid Id;
        public required long AccountId;
        public required string Text;
        [BsonRepresentation(BsonType.String)]
        public required ConfirmationPromptState State;
        public required DateTime CreatedAt;
        // The admin who created it; null for a service's
        public long? CreatedByAccountId;
        // The service token it was created with on the service API; null for an admin's
        public PromptOwner? Owner;
        public required DateTime ExpiresAt;
        public DateTime? FinishedAt;

        internal ConfirmationPrompt Copy()
        {
            ConfirmationPrompt copy = (ConfirmationPrompt)MemberwiseClone();
            copy.Owner = Owner?.Copy();
            return copy;
        }
    }

    /// <summary>
    /// The service token a prompt was created with, as it was then. The prompt is the token's: on the service API only
    /// the token sees and cancels it.
    /// </summary>
    [BsonNoId]
    public class PromptOwner
    {
        public required string Id;
        public required string Name;

        internal PromptOwner Copy()
        {
            return (PromptOwner)MemberwiseClone();
        }
    }
}
