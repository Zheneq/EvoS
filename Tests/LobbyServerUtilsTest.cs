using CentralServer.LobbyServer.Utils;

namespace Tests;

public class LobbyServerUtilsTest
{
    [Theory]
    [InlineData("Player#1234", "Player")]
    [InlineData("Player", "Player")]
    [InlineData("Player#", "Player")]
    [InlineData("#1234", "")]
    public void ExtractUsername(string handle, string expected)
    {
        Assert.Equal(expected, LobbyServerUtils.ExtractUsername(handle));
    }
}
