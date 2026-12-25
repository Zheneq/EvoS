using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using CentralServer.BridgeServer;
using CentralServer.LobbyServer.Gamemode;
using CentralServer.LobbyServer.Group;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.Utils;
using EvoS.Framework;
using EvoS.Framework.Constants.Enums;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;
using Prometheus;
using static MoreLinq.Extensions.ShuffleExtension;

namespace CentralServer.LobbyServer.Matchmaking
{
    public class MatchmakingQueue
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MatchmakingQueue));

        private readonly bool RankedMatchmaking;
        private readonly SubTypeCatalog _subTypes;
        // The matchmakers of a snapshot of the sub types, one for each, the asymmetric ones included. Built again, on the
        // update thread, for each new snapshot, so that a sub type's new contents and a new sub type reach matching.
        private SubTypeSnapshot _matchmakersSnapshot;
        private Dictionary<string, Matchmaker> _matchmakers;

        // A queued group: when it joined the queue, and the players it joined with. They are the ones told that it is
        // queued and, whoever is in the group by then, that it left (IQueueHost.OnGroupLeftQueue). Each change of the
        // group's members takes it out of the queue, but only after the change: by then a player who left it is no
        // longer a member, and one who joined it never was told it was queued.
        private sealed record QueueEntry(DateTime QueueTime, ImmutableList<long> Members);

        private readonly ConcurrentDictionary<long, QueueEntry> QueuedGroups = new();
        // Held around every removal from QueuedGroups, so that a match's groups leave the queue together or not at
        // all (TryTakeGroups). Nothing is called under it.
        private readonly Lock _removalLock = new();
        public readonly LobbyMatchmakingQueueInfo MatchmakingQueueInfo;
        public GameType GameType => MatchmakingQueueInfo.GameType;
        private readonly string GameTypeString;

        private readonly IQueueHost _host;
        private readonly IGroupRegistry _groups;
        private readonly IServerPool _servers;
        private readonly IQueuePriorityManager _priority;
        private readonly IClientNotifier _notifier;
        private readonly AccountDao _accounts;
        private readonly MatchHistoryDao _matchHistory;
        private readonly TimeProvider _time;

        private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

        private static readonly string[] LabelNames = { "queue","subType" };
        private static readonly Gauge MatchmakingTime = Metrics
            .CreateGauge(
                "evos_matchmaking_time_seconds",
                "Time spent in matchmaking routine last time.",
                LabelNames);
        internal static readonly Gauge QueueSize = Metrics
            .CreateGauge(
                "evos_matchmaking_queue_size",
                "Number of people in the queue.",
                LabelNames);
        private static readonly Summary TimeInQueue = Metrics
            .CreateSummary(
                "evos_matchmaking_time_in_queue_seconds",
                "How long does it take to get a game.",
                LabelNames,
                new SummaryConfiguration
                {
                    Objectives = new List<QuantileEpsilonPair>
                    {
                        new(0.5, 0.01),
                        new(0.75, 0.01),
                        new(0.9, 0.01),
                        new(0.95, 0.01),
                        new(0.98, 0.01),
                        new(0.99, 0.01),
                    },
                    MaxAge = TimeSpan.FromHours(1)
                });
        private static readonly Histogram PredictedChances = Metrics
            .CreateHistogram(
                "evos_matchmaking_predicted_chances_percent",
                "How likely is one of the teams to win",
                LabelNames,
                new HistogramConfiguration
                {
                    Buckets = new[] { .51, .52, .53, .54, .55, .56, .57, .58, .59, .60, .65, .70, .75, .90 }
                });

        public IEnumerable<long> GetRawQueuedGroups()
        {
            return QueuedGroups.ToArray().OrderBy(kv => kv.Value.QueueTime).Select(kv => kv.Key);
        }
        
        public IEnumerable<long> GetRawQueuedGroups(int subTypeIndex)
        {
            uint subTypeFlag = 1U << subTypeIndex;
            return GetRawQueuedGroups()
                .Where(groupId => (_groups.GetGroupSubTypeMask(groupId) & subTypeFlag) != 0);
        }

        // The queue's sub types now. An operation reads it once and keeps to it: a reload swaps it whole.
        private SubTypeSnapshot Snapshot => _subTypes.Get(GameType);

        // Each sub type, with the groups queued for it
        public List<(GameSubType SubType, List<long> GroupIds)> GetRawQueuedGroupsBySubType()
        {
            SubTypeSnapshot snapshot = Snapshot;
            return Enumerable.Range(0, snapshot.Count)
                .Select(i => (snapshot.GetSubType(i), GetRawQueuedGroups(i).ToList()))
                .ToList();
        }

        // Each sub type, with the players queued for it
        public List<(GameSubType SubType, List<long> AccountIds)> GetRawQueuedPlayersBySubType()
        {
            SubTypeSnapshot snapshot = Snapshot;
            return Enumerable.Range(0, snapshot.Count)
                .Select(i => (snapshot.GetSubType(i), GetRawQueuedGroups(i).SelectMany(_groups.GetGroupMembers).ToList()))
                .ToList();
        }
        
        public bool GetQueueTime(long groupId, out DateTime time)
        {
            bool queued = QueuedGroups.TryGetValue(groupId, out QueueEntry entry);
            time = queued ? entry.QueueTime : default;
            return queued;
        }

        // The players the group joined the queue with (see QueueEntry), none if it is not queued
        public IReadOnlyList<long> GetQueuedMembers(long groupId)
        {
            return QueuedGroups.TryGetValue(groupId, out QueueEntry entry) ? entry.Members : ImmutableList<long>.Empty;
        }

        // An asymmetric sub type without a config of its own has its base sub type's
        public MatchmakingConfiguration GetConf(string subType) => Snapshot.GetConf(subType);

        internal MatchmakingQueue(
            GameType gameType,
            bool isRanked,
            SubTypeCatalog subTypes,
            IQueueHost host,
            IGroupRegistry groups,
            IServerPool servers,
            IQueuePriorityManager priority,
            IClientNotifier notifier,
            AccountDao accounts,
            MatchHistoryDao matchHistory,
            TimeProvider time)
        {
            _host = host;
            _groups = groups;
            _servers = servers;
            _priority = priority;
            _notifier = notifier;
            _accounts = accounts;
            _matchHistory = matchHistory;
            _time = time;
            _subTypes = subTypes;
            GameTypeString = gameType.ToString();
            RankedMatchmaking = isRanked;
            MatchmakingQueueInfo = new LobbyMatchmakingQueueInfo()
            {
                QueueStatus = QueueStatus.Idle,
                QueuedPlayers = 0,
                ShowQueueSize = true,
                AverageWaitTime = TimeSpan.FromSeconds(0),
                GameConfig = new LobbyGameConfig()
                {
                    GameType = gameType,
                }
            };

            SubTypeSnapshot snapshot = Snapshot;
            UseSnapshot(snapshot);

            foreach (GameSubType subType in snapshot.SubTypes)
            {
                M(PredictedChances, subType).Publish();
            }
            M(PredictedChances).Publish();
        }

        // Called before each scrape, through MatchmakingManager.CollectMetrics
        internal void CollectMetrics()
        {
            SubTypeSnapshot snapshot = Snapshot;
            for (int i = 0; i < snapshot.Count; i++)
            {
                M(QueueSize, snapshot.GetSubType(i)).Set(GetRawPlayerCount(i));
            }

            M(QueueSize).Set(GetPlayerCount());
        }

        // Takes a new snapshot of the sub types in: the queue info the clients are sent, and the matchmakers
        private void UseSnapshot(SubTypeSnapshot snapshot)
        {
            MatchmakingQueueInfo.GameConfig.SubTypes = snapshot.SubTypes.ToList();
            _matchmakers = snapshot.SubTypes.ToDictionary(st => st.LocalizedName, st => MatchmakerFactory(snapshot, st));
            _matchmakersSnapshot = snapshot;
        }

        private Matchmaker MatchmakerFactory(SubTypeSnapshot snapshot, GameSubType st)
        {
            return RankedMatchmaking
                ? new MatchmakerRanked(_accounts, GameType, st, () => snapshot.GetConf(st.LocalizedName))
                : st.Mods is not null && st.Mods.Contains(GameSubType.SubTypeMods.AntiSocial)
                    ? new MatchmakerSingleGroup(_accounts, GameType, st)
                    : new MatchmakerFifo(_accounts, GameType, st);
        }

        public LobbyMatchmakingQueueInfo AddGroup(long groupId, out bool added)
        {
            var groupInfo = _groups.GetGroup(groupId);
            _host.UpdateSelectedSubTypes(groupInfo, false);
            log.Info($"Selected sub type mask for group {groupId}: {DebugFormatSubTypeMask(groupInfo.SubTypeMask)}");

            // TODO also check QueueRequirement
            
            ImmutableList<long> members = groupInfo.Members;
            bool restoredPriority = _priority.TryGetGroupQueueTime(members, out DateTime queueTime);
            if (!restoredPriority)
            {
                queueTime = UtcNow;
            }
            added = QueuedGroups.TryAdd(groupId, new QueueEntry(queueTime, members));
            if (added && restoredPriority)
            {
                _priority.Consume(members);
                log.Info($"Group {groupId} requeued with retained priority (queue time {queueTime:o})");
            }
            UpdateQueueInfo();
            if (added)
            {
                log.Info($"Added group {groupId} to {GameType} queue "
                         + $"with subqueues {DebugFormatSubTypeMask(groupInfo.SubTypeMask)}");
                log.Info($"{GetPlayerCount()} players in {GameType} queue ({QueuedGroups.Count} groups)");
            }
            else
            {
                log.Error($"Failed to add group {groupId} to {GameType} queue");
                _host.UpdateSelectedSubTypes(groupInfo);
            }

            return MatchmakingQueueInfo;
        }

        public bool RemoveGroup(long groupId)
        {
            bool removed;
            QueueEntry entry;
            lock (_removalLock)
            {
                removed = QueuedGroups.TryRemove(groupId, out entry);
            }
            if (removed)
            {
                OnGroupRemoved(groupId, entry);
            }
            return removed;
        }

        // After the lock: the host tells the players the group was queued with
        private void OnGroupRemoved(long groupId, QueueEntry entry)
        {
            UpdateQueueInfo();
            log.Info($"Removed group {groupId} from {GameType} queue");
            log.Info($"{GetPlayerCount()} players in {GameType} queue ({QueuedGroups.Count} groups)");
            _host.OnGroupLeftQueue(groupId, entry.Members);
        }

        // Takes every group of the match out of the queue, or none: none if a player is blocked from games or has a
        // queue block, or one of the groups has left the queue. One by one, a group that had left would be found
        // after the ones before it had left the queue and been told so. A block or a queue block is stored before
        // its unqueue (GamesBlocked, QueueBlockApplied) takes the player's group out, so one stored before the check
        // stops the match, whether that has happened yet or not, and so does one whose unqueue takes the group out
        // before the groups are taken. So the check needs no lock, and the accounts it reads are not read under one.
        // One whose unqueue comes after the take finds nothing to take out, and the player is put into the match.
        // Until the game has them join it (PvpGame.StartGameAsync, JoinGame, on this thread with nothing awaited
        // before it) they are neither queued nor in a game, so whoever set the block cannot see the match they are
        // about to play: it has to allow for that (doc 05, "Per-player blocks").
        private bool TryTakeGroups(Matchmaker.Match match, GameSubType subType)
        {
            QueuePlayerData blocked = match.Groups
                .SelectMany(g => g.Members)
                .FirstOrDefault(player => _host.IsBlockedFromMatch(player.AccountId, GameType));
            if (blocked is not null)
            {
                log.Info($"Player {blocked.AccountId} in the best match is blocked from games or the queue "
                         + $"({GameType} {subType.LocalizedName}). Retrying.");
                return false;
            }

            List<(long GroupId, QueueEntry Entry)> taken = [];
            lock (_removalLock)
            {
                if (match.Groups.Any(g => !QueuedGroups.ContainsKey(g.GroupID)))
                {
                    log.Info("One of the groups in the best match "
                             + $"left {GameType} queue ({subType.LocalizedName}). Retrying.");
                    return false;
                }

                foreach (Matchmaker.MatchmakingGroup group in match.Groups)
                {
                    // Every one is still there: removals only happen under the lock
                    QueuedGroups.TryRemove(group.GroupID, out QueueEntry entry);
                    taken.Add((group.GroupID, entry));
                }
            }

            foreach ((long groupId, QueueEntry entry) in taken)
            {
                OnGroupRemoved(groupId, entry);
            }
            return true;
        }

        public bool IsQueued(long groupId)
        {
            return QueuedGroups.ContainsKey(groupId);
        }

        public int GetPlayerCount()
        {
            return QueuedGroups.Keys
                .Select(_groups.GetGroup)
                .Sum(group => group?.Members.Count ?? 0);
        }

        public int GetRawPlayerCount(int subTypeIndex)
        {
            return GetRawQueuedGroups(subTypeIndex)
                .Select(_groups.GetGroup)
                .Sum(group => group?.Members.Count ?? 0);
        }

        public void Update()
        {
            log.Debug($"{GetPlayerCount()} players in {GameType} queue ({QueuedGroups.Count} groups)");

            SubTypeSnapshot snapshot = Snapshot;
            if (snapshot != _matchmakersSnapshot)
            {
                UseSnapshot(snapshot);
            }

            if (_host.Enabled)
            {
                UpdateQueueInfo();
                TryMatch(snapshot);
            }

            SendQueueStatusNotifications();
        }
        
        public class ScoredMatchWithSubType : IComparable<ScoredMatchWithSubType>
        {
            public ScoredMatchWithSubType(Matchmaker.ScoredMatch scoredMatch, int subTypeIndex)
            {
                ScoredMatch = scoredMatch;
                SubTypeIndex = subTypeIndex;
            }

            public Matchmaker.ScoredMatch ScoredMatch { get; }
            public int SubTypeIndex { get; }
            public Matchmaker.Match Match => ScoredMatch.Match;
            public float Score => ScoredMatch.Score;
        
            public int CompareTo(ScoredMatchWithSubType other)
            {
                return Score.CompareTo(other.Score);
            }
        }

        private Dictionary<int, List<Matchmaker.MatchmakingGroup>> GetAndConvertQueuedGroups(SubTypeSnapshot snapshot)
        {
            Dictionary<int, List<Matchmaker.MatchmakingGroup>> queuedGroupsBySubtype =
                new Dictionary<int, List<Matchmaker.MatchmakingGroup>>();

            lock (_groups.Lock)
            {
                for (int i = 0; i < snapshot.Count; i++)
                {
                    GameSubType subType = snapshot.GetSubType(i);

                    List<Matchmaker.MatchmakingGroup> queuedGroups;
                    if (snapshot.AsymmetricDescriptors.TryGetValue(subType.LocalizedName, out var descriptor))
                    {
                        if (descriptor.SkipMatchmaking)
                        {
                            queuedGroupsBySubtype[i] = [];
                            continue;
                        }

                        queuedGroups = [];
                        foreach (AsymmetricSubTypeDescriptor relDesc in GetDescriptorsForBase(snapshot, descriptor.BaseSubTypeIndex))
                        {
                            queuedGroups.AddRange(GetAndConvertRawQueuedGroups(snapshot, relDesc.SubTypeIndex, relDesc.NumControlledCharacters));
                        }
                        queuedGroups.AddRange(GetAndConvertRawQueuedGroups(snapshot, descriptor.BaseSubTypeIndex, 1));
                    }
                    else
                    {
                        queuedGroups = GetAndConvertRawQueuedGroups(snapshot, i, 1);
                    }
                    queuedGroupsBySubtype[i] = queuedGroups;
                }
            }

            return queuedGroupsBySubtype;
        }

        // TODO This logic has to be in sync with GetAndConvertQueuedGroups. Unite them.
        private List<long> GetEffectiveQueuedGroups(SubTypeSnapshot snapshot, int subTypeIndex)
        {
            GameSubType subType = snapshot.GetSubType(subTypeIndex);

            List<long> queuedGroups;
            if (snapshot.AsymmetricDescriptors.TryGetValue(subType.LocalizedName, out var descriptor))
            {
                if (descriptor.SkipMatchmaking)
                {
                    return [];
                }

                queuedGroups = [];
                foreach (AsymmetricSubTypeDescriptor relDesc in GetDescriptorsForBase(snapshot, descriptor.BaseSubTypeIndex))
                {
                    queuedGroups.AddRange(GetRawQueuedGroups(relDesc.SubTypeIndex));
                }
                queuedGroups.AddRange(GetRawQueuedGroups(descriptor.BaseSubTypeIndex));
            }
            else
            {
                queuedGroups = GetRawQueuedGroups(subTypeIndex).ToList();
            }
            return queuedGroups;
        }

        private static IEnumerable<AsymmetricSubTypeDescriptor> GetDescriptorsForBase(
            SubTypeSnapshot snapshot,
            int baseSubTypeIndex)
        {
            return snapshot.AsymmetricDescriptors.Values.Where(d => d.BaseSubTypeIndex == baseSubTypeIndex);
        }

        private List<Matchmaker.MatchmakingGroup> GetAndConvertRawQueuedGroups(
            SubTypeSnapshot snapshot,
            int subTypeIndex,
            int numControlledCharacters)
        {
            GameSubType subType = snapshot.GetSubType(subTypeIndex);
            string eloKey = Elo.GetEloKey(GameType, subType);
            string baseEloKey = snapshot.AsymmetricDescriptors.TryGetValue(subType.LocalizedName, out AsymmetricSubTypeDescriptor descriptor)
                ? Elo.GetEloKey(GameType, snapshot.GetSubType(descriptor.BaseSubTypeIndex))
                : null;
            return GetRawQueuedGroups(subTypeIndex)
                .Select(groupId =>
                {
                    if (!GetQueueTime(groupId, out DateTime queueTime))
                    {
                        log.Error($"Cannon fetch queue time for group {groupId}");
                        queueTime = UtcNow;
                    }

                    GroupInfo group = _groups.GetGroup(groupId);
                    if (group is null)
                    {
                        log.Error($"Group {groupId} is both queued and disbanded");
                        return null;
                    }

                    return new Matchmaker.MatchmakingGroup(
                        group.GroupId,
                        group.Members
                            .Select(id => new QueuePlayerData(id, eloKey, baseEloKey, subTypeIndex, numControlledCharacters))
                            .ToList(),
                        queueTime);
                })
                .Where(g => g is not null)
                .ToList();
        }

        // The matchmakers are the snapshot's (Update)
        private List<ScoredMatchWithSubType> FindMatches(
            SubTypeSnapshot snapshot,
            Dictionary<int, List<Matchmaker.MatchmakingGroup>> queuedGroupsBySubtype)
        {
            DateTime matchmakingIterationStartTime = UtcNow;
            List<ScoredMatchWithSubType> matches = new List<ScoredMatchWithSubType>();
            bool hasBaseTypeMatched = false;
            for (int i = 0; i < snapshot.Count; i++)
            {
                GameSubType subType = snapshot.GetSubType(i);

                // If any base subtype formed a match, skip all asymmetric variants
                if (snapshot.IsAsymmetric(subType.LocalizedName) && hasBaseTypeMatched)
                {
                    continue;
                }

                Matchmaker matchmaker = _matchmakers[subType.LocalizedName];
                using (M(MatchmakingTime, subType).NewTimer())
                {
                    int subTypeIndex = i;
                    List<ScoredMatchWithSubType> subQueueMatches = matchmaker
                        .GetMatchesRanked(queuedGroupsBySubtype[i], matchmakingIterationStartTime)
                        .Select(m => new ScoredMatchWithSubType(m, subTypeIndex))
                        .ToList();
                    matches.AddRange(subQueueMatches);

                    if (subQueueMatches.Count > 0)
                    {
                        if (!snapshot.IsAsymmetric(subType.LocalizedName))
                        {
                            hasBaseTypeMatched = true;
                        }
                        string queueString = string.Join(
                            ", ",
                            LobbyServerUtils.FormatMatchmakingGroups(
                                queuedGroupsBySubtype[i],
                                false,
                                matchmakingIterationStartTime));
                        log.Info($"Queue snapshot {MatchmakingQueueInfo.GameType} {subType.LocalizedName}: {queueString}");
                    }
                }
            }

            return matches;
        }

        private void StartBestMatch(SubTypeSnapshot snapshot, List<ScoredMatchWithSubType> matches)
        {
            foreach (var match in matches.OrderByDescending(m => m))
            {
                GameSubType subType = snapshot.GetSubType(match.SubTypeIndex);

                lock (_groups.Lock)
                {
                    HashSet<long> stillQueued = GetEffectiveQueuedGroups(snapshot, match.SubTypeIndex).ToHashSet();
                    if (match.Match.Groups.Any(g =>
                            !stillQueued.Contains(g.GroupID)
                            || !g.Is(_groups.GetGroup(g.GroupID))))
                    {
                        log.Info("One of the players in the best match "
                                 + $"left {MatchmakingQueueInfo.GameType} queue ({subType.LocalizedName}). "
                                 + "Retrying.");
                        continue;
                    }
                }

                // Not for a match that went stale: with no server running, the check launches one
                if (!CheckGameServerAvailable())
                {
                    log.Warn("No available game server to start a match");
                    return;
                }

                if (!TryTakeGroups(match.Match, subType))
                {
                    continue;
                }

                StartMatch(snapshot, match);

                DateTime now = UtcNow;
                foreach (Matchmaker.MatchmakingGroup matchmakingGroup in match.Match.Groups)
                {
                    double timeInQueueSeconds = (now - matchmakingGroup.QueueTime).TotalSeconds;
                    for (int i = 0; i < matchmakingGroup.Players; i++)
                    {
                        M(TimeInQueue, subType).Observe(timeInQueueSeconds);
                    }
                }

                float prediction = Elo.GetPrediction(match.Match.TeamA.Elo, match.Match.TeamB.Elo);
                if (!float.IsNaN(prediction))
                {
                    M(PredictedChances, subType).Observe(MathF.Max(prediction, 1 - prediction));
                }

                break;
            }
        }

        private void TryMatch(SubTypeSnapshot snapshot)
        {
            Dictionary<int, List<Matchmaker.MatchmakingGroup>> queuedGroupsBySubtype = GetAndConvertQueuedGroups(snapshot);
            List<ScoredMatchWithSubType> matches = FindMatches(snapshot, queuedGroupsBySubtype);
            StartBestMatch(snapshot, matches);
        }

        // The match's groups are out of the queue already (TryTakeGroups)
        private void StartMatch(SubTypeSnapshot snapshot, ScoredMatchWithSubType match)
        {
            Dictionary<long, DateTime> queueEntryTimes = new();
            foreach (Matchmaker.MatchmakingGroup groupInfo in match.Match.Groups)
            {
                foreach (QueuePlayerData member in groupInfo.Members)
                {
                    queueEntryTimes[member.AccountId] = groupInfo.QueueTime;
                }
            }

            var subTypeIndex = match.SubTypeIndex;
            if (snapshot.AsymmetricDescriptors.TryGetValue(snapshot.GetSubType(match.SubTypeIndex).LocalizedName, out var descriptor))
            {
                subTypeIndex = descriptor.BaseSubTypeIndex;
            }

            // The matchmaker's order says nothing about who plays which slot, so it is not kept
            _ = _host.StartGameAsync(
                match.Match.TeamA.MatchPlayerDataList.Shuffle().ToList(),
                match.Match.TeamB.MatchPlayerDataList.Shuffle().ToList(),
                GameType,
                snapshot.CloneSubTypes(),
                snapshot,
                subTypeIndex,
                queueEntryTimes)
                .LogError();
        }
        
        public bool CheckGameServerAvailable()
        {
            if (_servers.IsAnyServerAvailable()) return true;

            // If there is no game server already connected, we check if we can launch one
            string gameServer = EvosConfiguration.GetGameServerExecutable();
            if (gameServer.IsNullOrEmpty()) return false;
            
            // TODO: this will start a new game server every time the queue is run, which can cause multiple server that aren't needed to start
            using (var process = new Process())
            {
                try
                {
                    process.StartInfo = new ProcessStartInfo(gameServer, EvosConfiguration.GetGameServerExecutableArgs());
                    process.Start();
                }
                catch(Exception e)
                {
                    log.Error("Failed to start a game server", e);
                }   
            }
            return false;
        }

        public static string SelectMap(GameSubType gameSubType)
        {
            List<GameMapConfig> maps = gameSubType.GameMapConfigs.Where(x => x.IsActive).ToList();
            Random rand = new Random();
            int index = rand.Next(0, maps.Count);
            string selected = maps[index].Map;
            log.Info($"Selected {selected} out of {maps.Count} maps");
            return selected;
        }

        // subTypes: the sub types the game's match was made with, whose matchmaking config the update takes; the
        // queue's now if null
        public void OnGameEnded(
            LobbyGameInfo gameInfo,
            LobbyGameSummary gameSummary,
            GameSubType gameSubType,
            List<MatchPlayerData> players,
            SubTypeSnapshot subTypes)
        {
            Elo.OnGameEnded(
                gameInfo,
                gameSummary,
                players,
                (subTypes ?? Snapshot).GetConf(gameSubType.LocalizedName),
                UtcNow,
                _matchHistory.FindBySubType,
                (accountId, change) => _accounts.Update(accountId, AccountParts.Experience, change));
        }

        private void UpdateQueueInfo()
        {
            MatchmakingQueueInfo.QueuedPlayers = GetPlayerCount();
            MatchmakingQueueInfo.QueueStatus = _servers.IsAnyServerAvailable()
                ? QueueStatus.WaitingForHumans
                : QueueStatus.AllServersBusy;
        }

        private void SendQueueStatusNotifications()
        {
            List<long> queuedAccountIds = QueuedGroups.Keys.SelectMany(_groups.GetGroupMembers).ToList();
            var notify = new MatchmakingQueueStatusNotification
            {
                MatchmakingQueueInfo = MatchmakingQueueInfo
            };
            foreach (long accountId in queuedAccountIds)
            {
                _notifier.Send(accountId, notify);
            }
        }

        public ushort FilterSubTypeMask(GroupInfo groupInfo, ushort selectedSubTypeMask)
        {
            SubTypeSnapshot snapshot = Snapshot;
            ushort mask = FilterSubTypeMaskForGroup(snapshot, groupInfo, selectedSubTypeMask);
            mask = FilterSubTypeMaskForEligibility(snapshot, groupInfo, mask);

            if (mask == 0)
            {
                mask = groupInfo.IsSolo()
                    ? (ushort)1
                    : GetFallbackSubTypeMaskAllowedForGroups(snapshot, selectedSubTypeMask);

                log.Info($"No valid subqueues selected for group {groupInfo.GroupId}, "
                         + $"falling back to subtype mask {DebugFormatSubTypeMask(snapshot, mask)}");
            }

            return mask;
        }

        private ushort FilterSubTypeMaskForGroup(SubTypeSnapshot snapshot, GroupInfo groupInfo, ushort selectedSubTypeMask)
        {
            if (groupInfo.IsSolo())
            {
                return selectedSubTypeMask;
            }

            ushort allowedSubTypeMask = GetSubTypeMaskAllowedForGroups(snapshot);
            log.Info($"Selected for group {groupInfo.GroupId}: {DebugFormatSubTypeMask(snapshot, selectedSubTypeMask)}, "
                     + $"allowed for groups: {DebugFormatSubTypeMask(snapshot, allowedSubTypeMask)}");

            return (ushort)(allowedSubTypeMask & selectedSubTypeMask);
        }

        // TODO generalize into queue requirement
        private ushort FilterSubTypeMaskForEligibility(SubTypeSnapshot snapshot, GroupInfo groupInfo, ushort selectedSubTypeMask)
        {
            ushort mask = selectedSubTypeMask;
            IReadOnlyList<GameSubType> subTypes = snapshot.SubTypes;
            for (int i = 0; i < subTypes.Count; i++)
            {
                if ((mask & (1u << i)) != 0
                    && snapshot.AsymmetricDescriptors.TryGetValue(subTypes[i].LocalizedName, out var descriptor)
                    && descriptor != null)
                {
                    var account = _accounts.GetAccount(groupInfo.Leader);
                    if (account == null || !account.AccountComponent.IsVipOrHigher())
                    {
                        log.Info($"{account?.AccountId}/{account?.Handle} attempted to queue for asymmetric");
                        mask &= (ushort)~(1u << i);
                    }
                }
            }

            return mask;
        }

        private static ushort GetSubTypeMaskAllowedForGroups(SubTypeSnapshot snapshot)
        {
            ushort allowedSubTypeMask = 0;

            IReadOnlyList<GameSubType> subTypes = snapshot.SubTypes;
            for (int i = 0; i < subTypes.Count; i++)
            {
                if (!subTypes[i].Mods.Contains(GameSubType.SubTypeMods.NotAllowedForGroups))
                {
                    allowedSubTypeMask |= (ushort)(1u << i);
                }
            }

            return allowedSubTypeMask;
        }

        private ushort GetFallbackSubTypeMaskAllowedForGroups(SubTypeSnapshot snapshot, ushort selectedSubTypeMask)
        {
            IReadOnlyList<GameSubType> subTypes = snapshot.SubTypes;
            
            bool useAntiSocial = false;
            bool isAntiSocial = true;
            if (GameType == GameType.Coop)
            {
                // we need to keep the selected value of AI teammates flag in Coop
                useAntiSocial = true;
                for (int i = 0; i < subTypes.Count; i++)
                {
                    if ((selectedSubTypeMask & (1u << i)) != 0)
                    {
                        isAntiSocial = subTypes[i].Mods.Contains(GameSubType.SubTypeMods.AntiSocial);
                        break;
                    }
                }
            }

            // find first valid subtype
            for (int i = 0; i < subTypes.Count; i++)
            {
                var mods = subTypes[i].Mods;
                bool isAllowedForGroups = !mods.Contains(GameSubType.SubTypeMods.NotAllowedForGroups);
                bool isCorrectAntiSocial =
                    !useAntiSocial || isAntiSocial == mods.Contains(GameSubType.SubTypeMods.AntiSocial);
                if (isAllowedForGroups && isCorrectAntiSocial)
                {
                    return (ushort)(1u << i);
                }
            }

            return 0;
        }

        public string DebugFormatSubTypeMask(ushort subTypeMask) => DebugFormatSubTypeMask(Snapshot, subTypeMask);

        private static string DebugFormatSubTypeMask(SubTypeSnapshot snapshot, ushort subTypeMask)
        {
            return $"<{subTypeMask}> "
                   + string.Join(", ", snapshot.SubTypes
                       .Where((_, i) => (subTypeMask & (1u << i)) != 0)
                       .Select(st => st.LocalizedName));
        }

        // metrics helpers
        private TChild M<TChild>(Collector<TChild> metrics, GameSubType subType) where TChild : ChildBase
        {
            return metrics.WithLabels(GameTypeString, subType.LocalizedName);
        }

        private TChild M<TChild>(Collector<TChild> metrics) where TChild : ChildBase
        {
            return metrics.WithLabels(GameTypeString, "Total");
        }
    }
}
