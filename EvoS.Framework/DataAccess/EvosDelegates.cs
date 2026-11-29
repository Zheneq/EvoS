using System.Collections.Generic;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.Static;

namespace EvoS.Framework.DataAccess;

public delegate PersistedAccountData IAccountProvider(long accountId);
// MatchHistoryDao.FindBySubType
public delegate List<PersistedCharacterMatchData> IMatchHistoryProvider(MatchHistoryDao.SubTypeQuery query);
public delegate void IAccountUpdater(PersistedAccountData account);