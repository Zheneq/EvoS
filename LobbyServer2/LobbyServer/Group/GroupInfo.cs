using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using log4net;

namespace CentralServer.LobbyServer.Group
{
    public class GroupInfo
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(GroupInfo));

        public const GameType DefaultGameType = GameType.PvP;

        public readonly long GroupId;
        public readonly List<long> Members;
        public long Leader { get; private set; }
        public ushort SubTypeMask { get; set; }

        /// <summary>
        /// The game type the group queues for, shared by all members; set by the group manager under its lock
        /// </summary>
        public GameType SelectedGameType { get; internal set; }

        // Replaced atomically rather than modified, so that it can be read without a lock
        private ImmutableHashSet<long> _readyMembers = ImmutableHashSet<long>.Empty;

        public GroupInfo(long id, GameType selectedGameType = DefaultGameType)
        {
            this.GroupId = id;
            this.Members = new List<long>();
            this.Leader = -1;
            this.SubTypeMask = 1;
            this.SelectedGameType = selectedGameType;
        }

        public bool IsReady(long accountId)
        {
            return Volatile.Read(ref _readyMembers).Contains(accountId);
        }

        internal void SetReady(long accountId, bool ready)
        {
            ImmutableInterlocked.Update(ref _readyMembers, set => ready ? set.Add(accountId) : set.Remove(accountId));
        }

        public bool IsEmpty()
        {
            return Members.Count == 0;
        }

        public bool IsSolo()
        {
            return Members.Count == 1;
        }

        public bool IsLeader(long accountId)
        {
            return accountId == Leader;
        }

        public bool SetLeader(long accountId)
        {
            if (Members.Contains(accountId))
            {
                Leader = accountId;
                return true;
            }

            return false;
        }

        public void AddPlayer(long accountId)
        {
            if (Members.Contains(accountId))
            {
                log.Error($"Attempted to re-add player {accountId} to group {GroupId}");
            }
            Members.Add(accountId);
            if (Members.Count == 1)
            {
                Leader = accountId;
            }
        }

        public void RemovePlayer(long accountId)
        {
            if (!Members.Remove(accountId))
            {
                log.Error($"Attempted to remove player {accountId} from group {GroupId} when they weren't there");
                return;
            }
            SetReady(accountId, false);
            if (Members.Count == 0)
            {
                Leader = -1;
            }
            else if (Leader == accountId)
            {
                Leader = Members[0];
            }
        }
    }
}