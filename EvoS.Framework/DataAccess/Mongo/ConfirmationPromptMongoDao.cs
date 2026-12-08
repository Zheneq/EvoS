using System;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;
using MongoDB.Driver;

namespace EvoS.Framework.DataAccess.Mongo;

public class ConfirmationPromptMongoDao() :
    MongoDao<string, ConfirmationPromptDao.ConfirmationPrompt>(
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
        // Deletes a finished prompt once it has been finished for FinishedLifetime (Mongo looks once a minute), and
        // finds the recently finished ones for FindRecent. A pending prompt has no FinishedAt and is kept.
        new CreateIndexModel<ConfirmationPromptDao.ConfirmationPrompt>(
            Builders<ConfirmationPromptDao.ConfirmationPrompt>.IndexKeys
                .Ascending(p => p.FinishedAt),
            new CreateIndexOptions { ExpireAfter = ConfirmationPromptDao.FinishedLifetime })),
    ConfirmationPromptDao
{
    public ConfirmationPromptDao.ConfirmationPrompt Find(string id)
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

    public List<ConfirmationPromptDao.ConfirmationPrompt> FindRecent(DateTime finishedSince)
    {
        return c.Find(f.Eq(p => p.State, ConfirmationPromptState.Pending) | f.Gte(p => p.FinishedAt, finishedSince))
            .Sort(s.Descending(p => p.CreatedAt))
            .ToList();
    }

    public void Insert(ConfirmationPromptDao.ConfirmationPrompt prompt)
    {
        c.InsertOne(prompt);
    }

    public bool Finish(string id, ConfirmationPromptState state, DateTime finishedAt)
    {
        return c.UpdateOne(
                Key(id) & f.Eq(p => p.State, ConfirmationPromptState.Pending),
                u.Set(p => p.State, state).Set(p => p.FinishedAt, finishedAt))
            .ModifiedCount == 1;
    }
}
