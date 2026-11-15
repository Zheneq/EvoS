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

        /// <summary>
        /// The members in the order they joined. An immutable snapshot, so it can be read and enumerated without a
        /// lock; the group manager replaces it under its lock when a player joins or leaves. Read it once
        /// when you need a consistent view: two reads may return different lists.
        /// </summary>
        public ImmutableList<long> Members => Volatile.Read(ref _members);

        private ImmutableList<long> _members = ImmutableList<long>.Empty;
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
            ImmutableList<long> members = Members.Add(accountId);
            Volatile.Write(ref _members, members);
            if (members.Count == 1)
            {
                Leader = accountId;
            }
        }

        public void RemovePlayer(long accountId)
        {
            ImmutableList<long> members = Members.Remove(accountId);
            if (members == Members)
            {
                log.Error($"Attempted to remove player {accountId} from group {GroupId} when they weren't there");
                return;
            }
            Volatile.Write(ref _members, members);
            SetReady(accountId, false);
            if (members.Count == 0)
            {
                Leader = -1;
            }
            else if (Leader == accountId)
            {
                Leader = members[0];
            }
        }
    }
}