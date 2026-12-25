using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using Newtonsoft.Json;

namespace Tests.Lib;

/// <summary>
/// One cached account, which the code under test changes in place, and its <see cref="AccountComponent"/> as the
/// database has it: a copy made when the component is saved. Saving the last character writes that field only.
/// </summary>
public class ComponentSavesDao(PersistedAccountData account) : AccountDao
{
    public AccountComponent SavedAccountComponent { get; private set; } = Copy(account.AccountComponent);

    public PersistedAccountData? GetAccount(long accountId) => accountId == account.AccountId ? account : null;

    public void CreateAccount(PersistedAccountData data) => throw new NotSupportedException();

    public void UpdateAccount(PersistedAccountData data) => SavedAccountComponent = Copy(data.AccountComponent);

    public void UpdateLastCharacter(PersistedAccountData data) =>
        SavedAccountComponent.LastCharacter = data.AccountComponent.LastCharacter;

    public void UpdateCharacterComponent(PersistedAccountData data, CharacterType characterType)
    {
    }

    private static AccountComponent Copy(AccountComponent component) =>
        JsonConvert.DeserializeObject<AccountComponent>(
            JsonConvert.SerializeObject(component),
            new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace })!;
}
