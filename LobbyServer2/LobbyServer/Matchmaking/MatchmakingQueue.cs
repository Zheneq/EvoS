using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Misc;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;
using Newtonsoft.Json;
using Prometheus;
using static MoreLinq.Extensions.ShuffleExtension;
using StreamReader = System.IO.StreamReader;

namespace CentralServer.LobbyServer.Matchmaking
{
    public class MatchmakingQueue
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MatchmakingQueue));
        private const string ConfigPath = @"Config/Matchmaking/";

        private readonly bool RankedMatchmaking;
        private MatchmakingConfigBundle Conf = new(); // TODO move to MatchmakerRanked
        private readonly Dictionary<string, Matchmaker> Matchmakers;
        // Sub types already reported as having no matchmaker, so that each is logged once, not on every tick
        private readonly HashSet<string> _subTypesWithoutMatchmaker = new();
        // Errors in the asymmetric sub type configs already reported, so that each is logged once, not on every tick
        private readonly HashSet<string> _asymmetricConfigErrors = new();
        // Replaced as a whole on every config reload
        private Dictionary<string, AsymmetricSubTypeDescriptor> AsymmetricDescriptors = new();
        
        private readonly ConcurrentDictionary<long, DateTime> QueuedGroups = new();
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
            return QueuedGroups.OrderBy(kv => kv.Value).Select(kv => kv.Key);
        }
        
        public IEnumerable<long> GetRawQueuedGroups(int subTypeIndex)
        {
            uint subTypeFlag = 1U << subTypeIndex;
            return GetRawQueuedGroups()
                .Where(groupId => (_groups.GetGroupSubTypeMask(groupId) & subTypeFlag) != 0);
        }

        public GameSubType GetSubType(int subTypeIndex) => MatchmakingQueueInfo.GameConfig.SubTypes[subTypeIndex];

        /// <summary>
        /// The asymmetric sub type of this queue in which each player of <paramref name="baseSubTypeName"/> controls
        /// <paramref name="numControlledCharacters"/> characters, or null if there is none.
        /// </summary>
        public AsymmetricSubTypeDescriptor FindAsymmetricDescriptor(string baseSubTypeName, int numControlledCharacters)
        {
            return AsymmetricDescriptors.Values.FirstOrDefault(d =>
                d.BaseSubTypeName == baseSubTypeName && d.NumControlledCharacters == numControlledCharacters);
        }

        /// <summary>Whether the queue's sub type of that name is an asymmetric one.</summary>
        public bool IsAsymmetric(string subTypeName)
        {
            return AsymmetricDescriptors.ContainsKey(subTypeName);
        }

        public int SubTypeCount => MatchmakingQueueInfo.GameConfig.SubTypes.Count;
        
        public List<List<long>> GetRawQueuedGroupsBySubType()
        {
            var res = new List<List<long>>();
            for (int i = 0; i < SubTypeCount; i++)
            {
                res.Add(GetRawQueuedGroups(i).ToList());
            }

            return res;
        }
        
        public List<List<long>> GetRawQueuedPlayersBySubType()
        {
            var res = new List<List<long>>();
            for (int i = 0; i < SubTypeCount; i++)
            {
                res.Add(GetRawQueuedGroups(i)
                    .SelectMany(_groups.GetGroupMembers)
                    .ToList());
            }

            return res;
        }
        
        public bool GetQueueTime(long groupId, out DateTime time)
        {
            return QueuedGroups.TryGetValue(groupId, out time);
        }

        // An asymmetric sub type without a config of its own has its base sub type's
        public MatchmakingConfiguration GetConf(string subType)
        {
            if (Conf.subTypes.TryGetValue(subType, out var config))
            {
                return config;
            }

            if (AsymmetricDescriptors.TryGetValue(subType, out AsymmetricSubTypeDescriptor descriptor))
            {
                return GetConf(descriptor.BaseSubTypeName);
            }
            
            return Conf.Default;
        }

        internal MatchmakingQueue(
            GameType gameType,
            bool isRanked,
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

            ReloadConfig();

            // TODO handle matchmakers more carefully
            Matchmakers = MatchmakingQueueInfo.GameConfig.SubTypes
                .ToDictionary(st => st.LocalizedName, MatchmakerFactory);

            foreach (GameSubType subType in MatchmakingQueueInfo.GameConfig.SubTypes)
            {
                M(PredictedChances, subType).Publish();
            }
            M(PredictedChances).Publish();
        }

        // Called before each scrape, through MatchmakingManager.CollectMetrics
        internal void CollectMetrics()
        {
            for (int i = 0; i < SubTypeCount; i++)
            {
                GameSubType subType = GetSubType(i);
                M(QueueSize, subType).Set(GetRawPlayerCount(i));
            }

            M(QueueSize).Set(GetPlayerCount());
        }

        private Matchmaker MatchmakerFactory(GameSubType st)
        {
            return RankedMatchmaking
                ? new MatchmakerRanked(_accounts, GameType, st, () => GetConf(st.LocalizedName))
                : st.Mods is not null && st.Mods.Contains(GameSubType.SubTypeMods.AntiSocial)
                    ? new MatchmakerSingleGroup(_accounts, GameType, st)
                    : new MatchmakerFifo(_accounts, GameType, st);
        }

        // Adds the asymmetric sub type to the sub types and descriptors being loaded. Internal for MatchmakingQueueTest.
        internal void RegisterAsymmetricSubType(
            List<GameSubType> subTypes,
            Dictionary<string, AsymmetricSubTypeDescriptor> descriptors,
            AsymmetricSubTypeConfig config)
        {
            // Descriptors are found by name, and the sub types by the client: a nameless one would break both
            if (string.IsNullOrEmpty(config?.LocalizedName))
            {
                ReportAsymmetricConfigError("Cannot register an asymmetric subtype with no name "
                                            + $"(base subtype '{config?.BaseSubTypeName}')");
                return;
            }

            // Its players' games, controlling one character, would be recorded as the base's fillers' are (the base sub
            // type, one actor), so the two would build each other's confidence (Elo.UpdateConfidence); with none, its
            // players would take no slot in a team
            if (config.NumControlledCharacters < 2)
            {
                ReportAsymmetricConfigError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                                            + $"{config.NumControlledCharacters} controlled characters, "
                                            + "it takes at least 2");
                return;
            }

            // Descriptors are found by name, so one named like a sub type before it would pass that sub type off as
            // asymmetric. GetConf follows a descriptor to its base: one named like its base would loop forever,
            // overflowing the stack, which can't be caught and takes the lobby down.
            if (subTypes.Any(st => st.LocalizedName == config.LocalizedName))
            {
                ReportAsymmetricConfigError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                                            + "there already is a subtype with that name");
                return;
            }

            int baseIndex = subTypes.FindIndex(st => st.LocalizedName == config.BaseSubTypeName);
            if (baseIndex < 0)
            {
                ReportAsymmetricConfigError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                                            + $"base subtype '{config.BaseSubTypeName}' not found");
                return;
            }

            // The game is started as the base, and the base's groups join the pool as fillers controlling one character
            // each: an asymmetric base would start it as an advertised sub type (ControlAllBots, no bots), and take its
            // players in as fillers.
            if (descriptors.ContainsKey(config.BaseSubTypeName))
            {
                ReportAsymmetricConfigError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                                            + $"base subtype '{config.BaseSubTypeName}' is asymmetric");
                return;
            }

            // The advertised sub type has no bots, so its matchmaker fills each team with players, and the game, started
            // as the base, would add the base's bots on top of them
            GameSubType baseSubType = subTypes[baseIndex];
            if (baseSubType.TeamABots > 0 || baseSubType.TeamBBots > 0)
            {
                ReportAsymmetricConfigError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                                            + $"base subtype '{config.BaseSubTypeName}' has bots");
                return;
            }

            // A player who fits in neither team would never be matched
            int teamSize = Math.Max(baseSubType.TeamAPlayers, baseSubType.TeamBPlayers);
            if (config.NumControlledCharacters > teamSize)
            {
                ReportAsymmetricConfigError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                                            + $"{config.NumControlledCharacters} controlled characters, "
                                            + $"a team of base subtype '{config.BaseSubTypeName}' has {teamSize}");
                return;
            }

            // FindAsymmetricDescriptor looks them up by base and number of characters, and so did the match history
            // for the matches saved before MatchEntry.SubType (MatchHistoryMongoDao.AsymmetricSubTypes)
            AsymmetricSubTypeDescriptor sameRole = descriptors.Values.FirstOrDefault(d =>
                d.BaseSubTypeIndex == baseIndex && d.NumControlledCharacters == config.NumControlledCharacters);
            if (sameRole is not null)
            {
                ReportAsymmetricConfigError($"Cannot register asymmetric subtype {config.LocalizedName}: "
                                            + $"{sameRole.LocalizedName} already has {config.NumControlledCharacters} "
                                            + $"controlled characters on '{config.BaseSubTypeName}'");
                return;
            }

            // The first descriptor registered for a given base owns the active matchmaker pool.
            bool hasPrimary = descriptors.Values.Any(d => d.BaseSubTypeIndex == baseIndex && !d.SkipMatchmaking);

            var descriptor = new AsymmetricSubTypeDescriptor
            {
                LocalizedName = config.LocalizedName,
                BaseSubTypeName = config.BaseSubTypeName,
                NumControlledCharacters = config.NumControlledCharacters,
                BaseSubTypeIndex = baseIndex,
                SkipMatchmaking = hasPrimary,
                TurnTime = config.TurnTime,
                Requirements = config.Requirements,
            };
            GameSubType advertised = descriptor.CreateAdvertisedSubType(baseSubType);
            subTypes.Add(advertised);
            descriptor.SubTypeIndex = subTypes.Count - 1;
            //
            // Matchmakers[advertised.LocalizedName] = MatchmakerFactory(advertised);
            descriptors[advertised.LocalizedName] = descriptor;
            // The config is reloaded on every tick, only the sub types the previous load did not have are logged
            if (!AsymmetricDescriptors.ContainsKey(advertised.LocalizedName))
            {
                log.Info($"Registered asymmetric subtype '{advertised.LocalizedName}' "
                         + $"(N={descriptor.NumControlledCharacters}, skip mm={descriptor.SkipMatchmaking}) "
                         + $"derived from '{descriptor.BaseSubTypeName}'");
            }
        }

        // Until a restart: an entry fixed and broken again the same way is not reported again
        private void ReportAsymmetricConfigError(string error)
        {
            if (_asymmetricConfigErrors.Add(error))
            {
                log.Error(error);
            }
        }

        // Loads the sub types and the asymmetric descriptors aside and swaps them in at the end: the descriptors
        // decide which of them owns the matchmaking among themselves, without the previous load's, and other threads
        // never see a sub type list that is still being filled
        private void ReloadConfig()
        {
            List<GameSubType> subTypes = GameModeManager.LoadSubTypesForGameType(GameType);
            ReloadMatchmakingConfig(GameType);

            Dictionary<string, AsymmetricSubTypeDescriptor> descriptors = new();
            foreach (AsymmetricSubTypeConfig config in GameModeManager.LoadAsymmetricSubTypesForGameType(GameType))
            {
                RegisterAsymmetricSubType(subTypes, descriptors, config);
            }

            MatchmakingQueueInfo.GameConfig.SubTypes = subTypes;
            AsymmetricDescriptors = descriptors;
        }

        private void ReloadMatchmakingConfig(GameType gameType)
        {
            if (!RankedMatchmaking)
            {
                return;
            }
            
            JsonReader reader = null;
            try
            {
                reader = new JsonTextReader(new StreamReader(ConfigPath + gameType + ".json"));
                Conf = new JsonSerializer().Deserialize<MatchmakingConfigBundle>(reader);
            }
            catch (Exception e)
            {
                log.Error($"Failed to reload matchmaking config", e);
            }
            finally
            {
                reader?.Close();
            }
        }

        public LobbyMatchmakingQueueInfo AddGroup(long groupId, out bool added)
        {
            var groupInfo = _groups.GetGroup(groupId);
            _host.UpdateSelectedSubTypes(groupInfo, false);
            log.Info($"Selected sub type mask for group {groupId}: {DebugFormatSubTypeMask(groupInfo.SubTypeMask)}");

            // TODO also check QueueRequirement
            
            IReadOnlyList<long> members = groupInfo.Members;
            bool restoredPriority = _priority.TryGetGroupQueueTime(members, out DateTime queueTime);
            if (!restoredPriority)
            {
                queueTime = UtcNow;
            }
            added = QueuedGroups.TryAdd(groupId, queueTime);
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
            lock (_removalLock)
            {
                removed = QueuedGroups.TryRemove(groupId, out _);
            }
            if (removed)
            {
                OnGroupRemoved(groupId);
            }
            return removed;
        }

        // After the lock: the host tells the group's members
        private void OnGroupRemoved(long groupId)
        {
            UpdateQueueInfo();
            log.Info($"Removed group {groupId} from {GameType} queue");
            log.Info($"{GetPlayerCount()} players in {GameType} queue ({QueuedGroups.Count} groups)");
            _host.OnGroupLeftQueue(groupId);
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
                    QueuedGroups.TryRemove(group.GroupID, out _);
                }
            }

            foreach (Matchmaker.MatchmakingGroup group in match.Groups)
            {
                OnGroupRemoved(group.GroupID);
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

            // TODO UpdateSettings when file changes (and only then)
            ReloadConfig();

            if (_host.Enabled)
            {
                UpdateQueueInfo();
                TryMatch();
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

        private Dictionary<int, List<Matchmaker.MatchmakingGroup>> GetAndConvertQueuedGroups()
        {
            Dictionary<int, List<Matchmaker.MatchmakingGroup>> queuedGroupsBySubtype =
                new Dictionary<int, List<Matchmaker.MatchmakingGroup>>();

            lock (_groups.Lock)
            {
                for (int i = 0; i < SubTypeCount; i++)
                {
                    GameSubType subType = GetSubType(i);

                    List<Matchmaker.MatchmakingGroup> queuedGroups;
                    if (AsymmetricDescriptors.TryGetValue(subType.LocalizedName, out var descriptor))
                    {
                        if (descriptor.SkipMatchmaking)
                        {
                            queuedGroupsBySubtype[i] = [];
                            continue;
                        }

                        queuedGroups = [];
                        foreach (AsymmetricSubTypeDescriptor relDesc in GetDescriptorsForBase(descriptor.BaseSubTypeIndex))
                        {
                            queuedGroups.AddRange(GetAndConvertRawQueuedGroups(relDesc.SubTypeIndex, relDesc.NumControlledCharacters));
                        }
                        queuedGroups.AddRange(GetAndConvertRawQueuedGroups(descriptor.BaseSubTypeIndex, 1));
                    }
                    else
                    {
                        queuedGroups = GetAndConvertRawQueuedGroups(i, 1);
                    }
                    queuedGroupsBySubtype[i] = queuedGroups;
                }
            }

            return queuedGroupsBySubtype;
        }

        // TODO This logic has to be in sync with GetAndConvertQueuedGroups. Unite them.
        private List<long> GetEffectiveQueuedGroups(int subTypeIndex)
        {
            GameSubType subType = GetSubType(subTypeIndex);

            List<long> queuedGroups;
            if (AsymmetricDescriptors.TryGetValue(subType.LocalizedName, out var descriptor))
            {
                if (descriptor.SkipMatchmaking)
                {
                    return [];
                }

                queuedGroups = [];
                foreach (AsymmetricSubTypeDescriptor relDesc in GetDescriptorsForBase(descriptor.BaseSubTypeIndex))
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

        private IEnumerable<AsymmetricSubTypeDescriptor> GetDescriptorsForBase(int baseSubTypeIndex)
        {
            return AsymmetricDescriptors.Values.Where(d => d.BaseSubTypeIndex == baseSubTypeIndex);
        }

        private List<Matchmaker.MatchmakingGroup> GetAndConvertRawQueuedGroups(int subTypeIndex, int numControlledCharacters)
        {
            GameSubType subType = GetSubType(subTypeIndex);
            string eloKey = Elo.GetEloKey(GameType, subType);
            string baseEloKey = AsymmetricDescriptors.TryGetValue(subType.LocalizedName, out AsymmetricSubTypeDescriptor descriptor)
                ? Elo.GetEloKey(GameType, GetSubType(descriptor.BaseSubTypeIndex))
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

        private List<ScoredMatchWithSubType> FindMatches(
            Dictionary<int, List<Matchmaker.MatchmakingGroup>> queuedGroupsBySubtype)
        {
            DateTime matchmakingIterationStartTime = UtcNow;
            List<ScoredMatchWithSubType> matches = new List<ScoredMatchWithSubType>();
            bool hasBaseTypeMatched = false;
            for (int i = 0; i < SubTypeCount; i++)
            {
                GameSubType subType = GetSubType(i);

                // If any base subtype formed a match, skip all asymmetric variants
                if (AsymmetricDescriptors.TryGetValue(subType.LocalizedName, out _) && hasBaseTypeMatched)
                {
                    continue;
                }

                // Matchmakers are built with the queue, and the sub types are reloaded from the files on every tick
                if (!Matchmakers.TryGetValue(subType.LocalizedName, out Matchmaker matchmaker))
                {
                    if (_subTypesWithoutMatchmaker.Add(subType.LocalizedName))
                    {
                        log.Error($"No matchmaker for {GameType} sub type {subType.LocalizedName} (added after the " +
                                  "server started?), it is skipped until a restart");
                    }
                    continue;
                }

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
                        if (!AsymmetricDescriptors.ContainsKey(subType.LocalizedName))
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

        private void StartBestMatch(List<ScoredMatchWithSubType> matches)
        {
            foreach (var match in matches.OrderByDescending(m => m))
            {
                GameSubType subType = GetSubType(match.SubTypeIndex);
                
                lock (_groups.Lock)
                {
                    HashSet<long> stillQueued = GetEffectiveQueuedGroups(match.SubTypeIndex).ToHashSet();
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

                StartMatch(match);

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

        private void TryMatch()
        {
            Dictionary<int, List<Matchmaker.MatchmakingGroup>> queuedGroupsBySubtype = GetAndConvertQueuedGroups();
            List<ScoredMatchWithSubType> matches = FindMatches(queuedGroupsBySubtype);
            StartBestMatch(matches);
        }

        // The match's groups are out of the queue already (TryTakeGroups)
        private void StartMatch(ScoredMatchWithSubType match)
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
            if (AsymmetricDescriptors.TryGetValue(GetSubType(match.SubTypeIndex).LocalizedName, out var descriptor))
            {
                subTypeIndex = descriptor.BaseSubTypeIndex;
            }
            
            // The matchmaker's order says nothing about who plays which slot, so it is not kept
            _ = _host.StartGameAsync(
                match.Match.TeamA.MatchPlayerDataList.Shuffle().ToList(),
                match.Match.TeamB.MatchPlayerDataList.Shuffle().ToList(),
                GameType,
                MatchmakingQueueInfo.GameConfig.SubTypes.Select(st => st.Clone()).ToList(),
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

        public void OnGameEnded(LobbyGameInfo gameInfo, LobbyGameSummary gameSummary, GameSubType gameSubType, List<MatchPlayerData> players)
        {
            Elo.OnGameEnded(
                gameInfo,
                gameSummary,
                players,
                GetConf(gameSubType.LocalizedName),
                UtcNow,
                _accounts.GetAccount,
                _matchHistory.FindBySubType,
                _accounts.UpdateExperienceComponent);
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
            ushort mask = FilterSubTypeMaskForGroup(groupInfo, selectedSubTypeMask);
            mask = FilterSubTypeMaskForEligibility(groupInfo, mask);

            if (mask == 0)
            {
                mask = groupInfo.IsSolo()
                    ? (ushort)1
                    : GetFallbackSubTypeMaskAllowedForGroups(selectedSubTypeMask);

                log.Info($"No valid subqueues selected for group {groupInfo.GroupId}, "
                         + $"falling back to subtype mask {DebugFormatSubTypeMask(mask)}");
            }
            
            return mask;
        }
        
        public ushort FilterSubTypeMaskForGroup(GroupInfo groupInfo, ushort selectedSubTypeMask)
        {
            if (groupInfo.IsSolo())
            {
                return selectedSubTypeMask;
            }

            ushort allowedSubTypeMask = GetSubTypeMaskAllowedForGroups();
            log.Info($"Selected for group {groupInfo.GroupId}: {DebugFormatSubTypeMask(selectedSubTypeMask)}, "
                     + $"allowed for groups: {DebugFormatSubTypeMask(allowedSubTypeMask)}");

            return (ushort)(allowedSubTypeMask & selectedSubTypeMask);
        }

        // TODO generalize into queue requirement
        public ushort FilterSubTypeMaskForEligibility(GroupInfo groupInfo, ushort selectedSubTypeMask)
        {
            ushort mask = selectedSubTypeMask;
            List<GameSubType> subTypes = MatchmakingQueueInfo.GameConfig.SubTypes;
            for (int i = 0; i < subTypes.Count; i++)
            {
                if ((mask & (1u << i)) != 0
                    && AsymmetricDescriptors.TryGetValue(subTypes[i].LocalizedName, out var descriptor)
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

        private ushort GetSubTypeMaskAllowedForGroups()
        {
            ushort allowedSubTypeMask = 0;

            List<GameSubType> subTypes = MatchmakingQueueInfo.GameConfig.SubTypes;
            for (int i = 0; i < subTypes.Count; i++)
            {
                if (!subTypes[i].Mods.Contains(GameSubType.SubTypeMods.NotAllowedForGroups))
                {
                    allowedSubTypeMask |= (ushort)(1u << i);
                }
            }

            return allowedSubTypeMask;
        }

        private ushort GetFallbackSubTypeMaskAllowedForGroups(ushort selectedSubTypeMask)
        {
            List<GameSubType> subTypes = MatchmakingQueueInfo.GameConfig.SubTypes;
            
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

        private List<GameSubType> GetSubTypesFromMask(ushort mask)
        {
            return MatchmakingQueueInfo.GameConfig.SubTypes
                .Where((t, i) => (mask & (1u << i)) != 0)
                .ToList();
        }

        public string DebugFormatSubTypeMask(ushort subTypeMask)
        {
            return $"<{subTypeMask}> "
                   + string.Join(", ", GetSubTypesFromMask(subTypeMask).Select(st => st.LocalizedName));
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
