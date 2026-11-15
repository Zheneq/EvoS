using CentralServer.LobbyServer.Group;

namespace Tests.Lib;

public static class GroupInvariants
{
    /// <summary>
    /// Every online player is in exactly one group, and <c>GetGroupID</c> agrees with the groups' members
    /// </summary>
    public static void AssertConsistent(IGroupRegistry groups, IEnumerable<long> onlinePlayers)
    {
        List<GroupInfo> allGroups = groups.GetGroups();
        foreach (long accountId in onlinePlayers)
        {
            GroupInfo group = Assert.Single(allGroups, g => g.Members.Contains(accountId));
            Assert.Equal(group.GroupId, groups.GetGroupID(accountId));
        }
        foreach (GroupInfo group in allGroups)
        {
            Assert.All(group.Members, member => Assert.Equal(group.GroupId, groups.GetGroupID(member)));
        }
    }
}
