using System;
using System.Collections.Generic;
using System.Linq;
using EvoS.Framework.Network.Static;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace EvoS.Framework.DataAccess;

/// <summary>The parts of an account that a change is made to: the ones copied for it and saved after it.</summary>
[Flags]
public enum AccountParts
{
    None = 0,
    Account = 1 << 0,
    Admin = 1 << 1,
    Bank = 1 << 2,
    Social = 1 << 3,
    Experience = 1 << 4,
    /// <summary>The data of every character. Slow to copy: name the character instead if only one changes.</summary>
    Characters = 1 << 5,
    ApiKey = 1 << 6,
}

/// <summary>
/// Copies an account for a change. Only the parts that change are copied, the rest is shared with the original: a whole
/// account takes about 20 ms to copy, a component well under 1 ms.
/// </summary>
public static class AccountCopy
{
    // Registers the serializers accounts are stored with, which are needed without a database too
    static AccountCopy() => Mongo.MongoDB.GetInstance();

    /// <param name="character">A character whose data is copied besides <paramref name="parts"/>.</param>
    public static PersistedAccountData Of(PersistedAccountData account, AccountParts parts, CharacterType? character = null)
    {
        PersistedAccountData copy = (PersistedAccountData)account.Clone();
        if (parts.HasFlag(AccountParts.Account))
        {
            copy.AccountComponent = Copy(account.AccountComponent);
        }
        if (parts.HasFlag(AccountParts.Admin))
        {
            copy.AdminComponent = Copy(account.AdminComponent);
        }
        if (parts.HasFlag(AccountParts.Bank))
        {
            copy.BankComponent = Copy(account.BankComponent);
        }
        if (parts.HasFlag(AccountParts.Social))
        {
            copy.SocialComponent = Copy(account.SocialComponent);
        }
        if (parts.HasFlag(AccountParts.Experience))
        {
            copy.ExperienceComponent = Copy(account.ExperienceComponent);
        }
        if (parts.HasFlag(AccountParts.Characters))
        {
            copy.CharacterData = new Dictionary<CharacterType, PersistedCharacterData>();
            foreach ((CharacterType type, PersistedCharacterData data) in account.CharacterData)
            {
                copy.CharacterData.Add(type, Copy(data));
            }
        }
        else if (character.HasValue)
        {
            copy.CharacterData = new Dictionary<CharacterType, PersistedCharacterData>(account.CharacterData);
            if (account.CharacterData.TryGetValue(character.Value, out PersistedCharacterData data))
            {
                copy.CharacterData[character.Value] = Copy(data);
            }
        }
        return copy;
    }

    /// <summary>
    /// What a change of these parts must leave alone, as the database would keep it. Compared before and after a change by
    /// <see cref="CheckUndeclared"/>. As slow as copying a whole account, so it is for debug builds only.
    /// </summary>
    public static byte[] Undeclared(PersistedAccountData account, AccountParts parts, CharacterType? character = null)
    {
        PersistedAccountData rest = (PersistedAccountData)account.Clone();
        if (parts.HasFlag(AccountParts.Account)) rest.AccountComponent = null;
        if (parts.HasFlag(AccountParts.Admin)) rest.AdminComponent = null;
        if (parts.HasFlag(AccountParts.Bank)) rest.BankComponent = null;
        if (parts.HasFlag(AccountParts.Social)) rest.SocialComponent = null;
        if (parts.HasFlag(AccountParts.Experience)) rest.ExperienceComponent = null;
        if (parts.HasFlag(AccountParts.ApiKey)) rest.ApiKey = null;
        if (parts.HasFlag(AccountParts.Characters))
        {
            rest.CharacterData = null;
        }
        else if (character.HasValue)
        {
            rest.CharacterData = new Dictionary<CharacterType, PersistedCharacterData>(account.CharacterData);
            rest.CharacterData.Remove(character.Value);
        }
        return rest.ToBson();
    }

    /// <param name="before"><see cref="Undeclared"/> before the change.</param>
    /// <exception cref="InvalidOperationException">The change touched something it did not declare.</exception>
    public static void CheckUndeclared(
        byte[] before,
        PersistedAccountData account,
        AccountParts parts,
        CharacterType? character = null)
    {
        byte[] after = Undeclared(account, parts, character);
        if (before.AsSpan().SequenceEqual(after))
        {
            return;
        }

        BsonDocument was = BsonSerializer.Deserialize<BsonDocument>(before);
        BsonDocument now = BsonSerializer.Deserialize<BsonDocument>(after);
        IEnumerable<string> changed = was.Names.Union(now.Names)
            .Where(name => !Equals(was.GetValue(name, null), now.GetValue(name, null)));
        throw new InvalidOperationException(
            $"A change of account {account.AccountId} declared {parts}{(character.HasValue ? $" and {character}" : "")}"
            + $" but also changed {string.Join(", ", changed)}: this is not saved, and may be shared with other threads");
    }

    // As the database would give it back. Not through JSON, which leaves out what the client is not sent, such as the
    // blocked accounts.
    private static T Copy<T>(T value) where T : class
    {
        return value is null ? null : BsonSerializer.Deserialize<T>(value.ToBson());
    }
}
