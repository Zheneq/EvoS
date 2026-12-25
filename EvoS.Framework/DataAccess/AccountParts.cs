using System;
using System.Collections.Generic;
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

    // As the database would give it back. Not through JSON, which leaves out what the client is not sent, such as the
    // blocked accounts.
    private static T Copy<T>(T value) where T : class
    {
        return value is null ? null : BsonSerializer.Deserialize<T>(value.ToBson());
    }
}
