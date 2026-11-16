using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using CharacterManager = EvoS.DirectoryServer.Character.CharacterManager;

namespace Tests;

public class PersistedAccountDataTest
{
    private static PersistedAccountData MakeAccount()
    {
        return new PersistedAccountData
        {
            AccountId = 1,
            AccountComponent = new AccountComponent { LastCharacter = CharacterType.Scoundrel },
            CharacterData = CharacterManager.GetPersistedCharacterData(1),
        };
    }

    [Fact]
    public void GetCharacterInfo_LastCharacterByDefault()
    {
        Assert.Equal(CharacterType.Scoundrel, MakeAccount().GetCharacterInfo().CharacterType);
    }

    [Fact]
    public void GetCharacterInfo_GivenCharacter()
    {
        Assert.Equal(CharacterType.Rampart, MakeAccount().GetCharacterInfo(CharacterType.Rampart).CharacterType);
    }
}
