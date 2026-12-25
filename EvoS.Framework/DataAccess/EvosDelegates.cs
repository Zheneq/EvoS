using System;
using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;

namespace EvoS.Framework.DataAccess;

public delegate PersistedAccountData IAccountProvider(long accountId);
// MatchHistoryDao.FindBySubType
public delegate List<PersistedCharacterMatchData> IMatchHistoryProvider(MatchHistoryDao.SubTypeQuery query);
// Changes an account's ExperienceComponent and saves it (AccountDao.Update). Returns the account as it is after
public delegate PersistedAccountData IAccountUpdater(long accountId, Action<PersistedAccountData> change);