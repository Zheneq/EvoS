using System;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;
using MongoDB.Driver;

namespace EvoS.Framework.DataAccess.Mongo;

public class ConfirmationPromptMongoDao() :
    MongoDao<Guid, ConfirmationPromptDao.ConfirmationPrompt>(
        "confirmation_prompts",
        // FindPending
        new CreateIndexModel<ConfirmationPromptDao.ConfirmationPrompt>(
            Builders<ConfirmationPromptDao.ConfirmationPrompt>.IndexKeys
                .Ascending(p => p.AccountId)
                .Ascending(p => p.State)
                .Ascending(p => p.CreatedAt)),
        // FindExpired, and the pending ones for FindRecent
        new CreateIndexModel<ConfirmationPromptDao.ConfirmationPrompt>(
            Builders<ConfirmationPromptDao.ConfirmationPrompt>.IndexKeys
                .Ascending(p => p.State)
                .Ascending(p => p.ExpiresAt)),
        // FindRecent of a service token, its pending ones by the state, and CountPending
        new CreateIndexModel<ConfirmationPromptDao.ConfirmationPrompt>(
            Builders<ConfirmationPromptDao.ConfirmationPrompt>.IndexKeys
                .Ascending(p => p.Owner.Id)
                .Ascending(p => p.State)),
        // Deletes a finished prompt once it has been finished for FinishedLifetime (Mongo looks once a minute), and
        // finds the recently finished ones for FindRecent. A pending prompt has no FinishedAt and is kept.
        new CreateIndexModel<ConfirmationPromptDao.ConfirmationPrompt>(
            Builders<ConfirmationPromptDao.ConfirmationPrompt>.IndexKeys
                .Ascending(p => p.FinishedAt),
            new CreateIndexOptions { ExpireAfter = ConfirmationPromptDao.FinishedLifetime })),
    ConfirmationPromptDao
{
    public ConfirmationPromptDao.ConfirmationPrompt Find(Guid id)
    {
        return findById(id);
    }

    public List<ConfirmationPromptDao.ConfirmationPrompt> FindPending(long accountId)
    {
        return c.Find(f.Eq(p => p.AccountId, accountId) & f.Eq(p => p.State, ConfirmationPromptState.Pending))
            .Sort(s.Ascending(p => p.CreatedAt))
            .ToList();
    }

    public List<ConfirmationPromptDao.ConfirmationPrompt> FindExpired(DateTime now)
    {
        return c.Find(f.Eq(p => p.State, ConfirmationPromptState.Pending) & f.Lte(p => p.ExpiresAt, now))
            .Sort(s.Ascending(p => p.CreatedAt))
            .ToList();
    }

    public List<ConfirmationPromptDao.ConfirmationPrompt> FindRecent(DateTime finishedSince, string ownerId)
    {
        FilterDefinition<ConfirmationPromptDao.ConfirmationPrompt> recent =
            f.Eq(p => p.State, ConfirmationPromptState.Pending) | f.Gte(p => p.FinishedAt, finishedSince);
        if (ownerId is not null)
        {
            recent = f.Eq(p => p.Owner.Id, ownerId) & recent;
        }
        return c.Find(recent)
            .Sort(s.Descending(p => p.CreatedAt))
            .ToList();
    }

    public int CountPending(string ownerId)
    {
        return (int)c.CountDocuments(
            f.Eq(p => p.Owner.Id, ownerId) & f.Eq(p => p.State, ConfirmationPromptState.Pending));
    }

    public void Insert(ConfirmationPromptDao.ConfirmationPrompt prompt)
    {
        c.InsertOne(prompt);
    }

    public bool Finish(Guid id, ConfirmationPromptState state, DateTime finishedAt)
    {
        return c.UpdateOne(
                Key(id) & f.Eq(p => p.State, ConfirmationPromptState.Pending),
                u.Set(p => p.State, state).Set(p => p.FinishedAt, finishedAt))
            .ModifiedCount == 1;
    }
}
