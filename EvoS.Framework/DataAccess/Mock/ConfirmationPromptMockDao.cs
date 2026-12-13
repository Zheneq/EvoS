using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using EvoS.Framework.DataAccess.Daos;

namespace EvoS.Framework.DataAccess.Mock;

/// <summary>
/// Keeps every prompt, the finished ones included: it has no clock to delete them by. <see cref="FindRecent"/> leaves
/// out the ones finished before the time it is given, as the Mongo DAO's does.
/// </summary>
public class ConfirmationPromptMockDao : ConfirmationPromptDao
{
    // Stores and hands out copies, as the database does, so that changing a prompt that was found changes nothing stored
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, ConfirmationPromptDao.ConfirmationPrompt> _store = new();

    public ConfirmationPromptDao.ConfirmationPrompt Find(Guid id)
    {
        lock (_lock)
        {
            return _store.GetValueOrDefault(id)?.Copy();
        }
    }

    public List<ConfirmationPromptDao.ConfirmationPrompt> FindPending(long accountId)
    {
        lock (_lock)
        {
            return _store.Values
                .Where(p => p.AccountId == accountId && p.State == ConfirmationPromptState.Pending)
                .OrderBy(p => p.CreatedAt)
                .Select(p => p.Copy())
                .ToList();
        }
    }

    public List<ConfirmationPromptDao.ConfirmationPrompt> FindExpired(DateTime now)
    {
        lock (_lock)
        {
            return _store.Values
                .Where(p => p.State == ConfirmationPromptState.Pending && p.ExpiresAt <= now)
                .OrderBy(p => p.CreatedAt)
                .Select(p => p.Copy())
                .ToList();
        }
    }

    public List<ConfirmationPromptDao.ConfirmationPrompt> FindRecent(DateTime finishedSince, string ownerId)
    {
        lock (_lock)
        {
            return _store.Values
                .Where(p => ownerId is null || p.Owner?.Id == ownerId)
                .Where(p => p.State == ConfirmationPromptState.Pending || p.FinishedAt >= finishedSince)
                .OrderByDescending(p => p.CreatedAt)
                .Select(p => p.Copy())
                .ToList();
        }
    }

    public int CountPending(string ownerId)
    {
        lock (_lock)
        {
            return _store.Values.Count(p => p.Owner?.Id == ownerId && p.State == ConfirmationPromptState.Pending);
        }
    }

    public void Insert(ConfirmationPromptDao.ConfirmationPrompt prompt)
    {
        lock (_lock)
        {
            _store.Add(prompt.Id, prompt.Copy());
        }
    }

    public bool Finish(Guid id, ConfirmationPromptState state, DateTime finishedAt)
    {
        lock (_lock)
        {
            if (!_store.TryGetValue(id, out ConfirmationPromptDao.ConfirmationPrompt prompt)
                || prompt.State != ConfirmationPromptState.Pending)
            {
                return false;
            }

            prompt.State = state;
            prompt.FinishedAt = finishedAt;
            return true;
        }
    }
}
