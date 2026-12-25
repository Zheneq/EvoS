using System.Collections.Generic;
using CentralServer.LobbyServer.Session;
using CentralServer.LobbyServer.TrustWar;
using EvoS.DirectoryServer.Inventory;
using EvoS.Framework;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using EvoS.Framework.Network.NetworkMessages;
using EvoS.Framework.Network.Static;
using log4net;

namespace CentralServer.LobbyServer.Account;

public class AccountModule : ILobbyModule
{
    private static readonly ILog log = LogManager.GetLogger(typeof(AccountModule));
    private readonly IClientConnection _conn;
    private readonly AccountDao _accounts;

    public AccountModule(IClientConnection conn, AccountDao accounts)
    {
        _conn = conn;
        _accounts = accounts;
    }

    public void Register(IHandlerRegistry registry)
    {
        registry.Register<OptionsNotification>(HandleOptionsNotification);
        registry.Register<EvosOptionsNotification>(HandleEvosOptionsNotification);
        registry.Register<EvosOptionsNotificationLegacy>(HandleEvosOptionsNotificationLegacy);
        registry.Register<CustomKeyBindNotification>(HandleCustomKeyBindNotification);
        registry.Register<SetDevTagRequest>(HandleSetDevTagRequest);
        registry.Register<UpdateUIStateRequest>(HandleUpdateUIStateRequest);
        registry.Register<SetRegionRequest>(HandleSetRegionRequest);
        registry.Register<LoadingScreenToggleRequest>(HandleLoadingScreenToggleRequest);
        registry.Register<CheckRAFStatusRequest>(HandleCheckRAFStatusRequest);
        registry.Register<SendRAFReferralEmailsRequest>(HandleSendRAFReferralEmailsRequest);
        registry.Register<CheckAccountStatusRequest>(HandleCheckAccountStatusRequest);
        registry.Register<PlayerMatchDataRequest>(HandlePlayerMatchDataRequest);
        registry.Register<SelectBannerRequest>(HandleSelectBannerRequest);
        registry.Register<SelectTitleRequest>(HandleSelectTitleRequest);
        registry.Register<SelectRibbonRequest>(HandleSelectRibbonRequest);
    }

    private void HandleOptionsNotification(OptionsNotification notification)
    {
        HandleEvosOptionsNotification(EvosOptionsNotification.Of(notification));
    }

    private void HandleEvosOptionsNotification(EvosOptionsNotification notification)
    {
        DB.Get().UserMetadataDao.UpsertOptions(_conn.AccountId, notification);
    }

    private void HandleEvosOptionsNotificationLegacy(EvosOptionsNotificationLegacy notification)
    {
        DB.Get().UserMetadataDao.UpsertOptions(_conn.AccountId, notification.ToCurrent());
    }

    private void HandleCustomKeyBindNotification(CustomKeyBindNotification notification)
    {
        _accounts.Update(_conn.AccountId, AccountParts.Account, account =>
            account.AccountComponent.KeyCodeMapping = notification.CustomKeyBinds);
    }

    private void HandleSetDevTagRequest(SetDevTagRequest request)
    {
        PersistedAccountData account = _accounts.GetAccount(_conn.AccountId);
        if (account == null)
        {
            return;
        }
        if (account.AccountComponent.IsDev())
        {
            _accounts.Update(_conn.AccountId, AccountParts.Account, acc =>
                acc.AccountComponent.DisplayDevTag = request.active);
            _conn.Send(new SetDevTagResponse()
            {
                Success = true,
            });
        }
        else
        {
            _conn.Send(new SetDevTagResponse()
            {
                Success = false,
            });
        }
    }

    //Allows to get rid of the flashy New tag next to store for existing users
    private void HandleUpdateUIStateRequest(UpdateUIStateRequest request)
    {
        log.Info($"Player {_conn.AccountId} requested UIState {request.UIState} {request.StateValue}");
        _accounts.Update(_conn.AccountId, AccountParts.Account, account =>
            account.AccountComponent.UIStates[request.UIState] = request.StateValue);
    }

    private void HandleSetRegionRequest(SetRegionRequest request)
    {
    }

    private void HandleLoadingScreenToggleRequest(LoadingScreenToggleRequest request)
    {
        bool toggled = _accounts.TryUpdate(
            _conn.AccountId,
            AccountParts.Account,
            account =>
            {
                Dictionary<int, bool> bgs = account.AccountComponent.UnlockedLoadingScreenBackgroundIdsToActivatedState;
                if (!bgs.ContainsKey(request.LoadingScreenId))
                {
                    return false;
                }
                bgs[request.LoadingScreenId] = request.NewState;
                return true;
            },
            out _);
        if (toggled)
        {
            _conn.Send(new LoadingScreenToggleResponse
            {
                LoadingScreenId = request.LoadingScreenId,
                CurrentState = request.NewState,
                Success = true,
                ResponseId = request.RequestId
            });
        }
        else
        {
            _conn.Send(new LoadingScreenToggleResponse
            {
                LoadingScreenId = request.LoadingScreenId,
                Success = false,
                ResponseId = request.RequestId
            });
        }
    }

    private void HandleCheckRAFStatusRequest(CheckRAFStatusRequest request)
    {
        CheckRAFStatusResponse response = new CheckRAFStatusResponse()
        {
            ReferralCode = "sampletext",
            ResponseId = request.RequestId
        };
        _conn.Send(response);
    }

    private void HandleSendRAFReferralEmailsRequest(SendRAFReferralEmailsRequest request)
    {
        _conn.Send(new SendRAFReferralEmailsResponse
        {
            Success = false,
            ResponseId = request.RequestId
        });
    }

    private void HandleCheckAccountStatusRequest(CheckAccountStatusRequest request)
    {
        CheckAccountStatusResponse response = new CheckAccountStatusResponse()
        {
            QuestOffers = new QuestOfferNotification() { OfferDailyQuest = false },
            ResponseId = request.RequestId
        };
        _conn.Send(response);

        if (LobbyConfiguration.IsTrustWarEnabled())
        {
            PersistedAccountData account = _accounts.GetAccount(_conn.AccountId);

            for (int i = 0; i < 3; i++)
            {
                _conn.Send(new PlayerFactionContributionChangeNotification()
                {
                    CompetitionId = 1,
                    FactionId = i,
                    AmountChanged = 0,
                    TotalXP = TrustWarManager.GetTotalXPByFactionID(account, i),
                    AccountID = account.AccountId,
                });
            }
        }
    }

    private void HandlePlayerMatchDataRequest(PlayerMatchDataRequest request)
    {
        PlayerMatchDataResponse response = new PlayerMatchDataResponse
        {
            MatchData = DB.Get().MatchHistoryDao.Find(_conn.AccountId),
            ResponseId = request.RequestId
        };
        _conn.Send(response);
    }

    private void HandleSelectBannerRequest(SelectBannerRequest request)
    {
        PersistedAccountData account = _accounts.Update(_conn.AccountId, AccountParts.Account, acc =>
        {
            //  Modify the correct type of banner
            if (InventoryManager.BannerIsForeground(request.BannerID))
            {
                acc.AccountComponent.SelectedForegroundBannerID = request.BannerID;
            }
            else
            {
                acc.AccountComponent.SelectedBackgroundBannerID = request.BannerID;
            }
        });

        _conn.OnAccountVisualsUpdated();

        // Send response
        _conn.Send(new SelectBannerResponse()
        {
            BackgroundBannerID = account.AccountComponent.SelectedBackgroundBannerID,
            ForegroundBannerID = account.AccountComponent.SelectedForegroundBannerID,
            ResponseId = request.RequestId
        });
    }

    private void HandleSelectTitleRequest(SelectTitleRequest request)
    {
        bool selected = _accounts.TryUpdate(
            _conn.AccountId,
            AccountParts.Account,
            acc =>
            {
                if (!acc.AccountComponent.UnlockedTitleIDs.Contains(request.TitleID) && request.TitleID != -1)
                {
                    return false;
                }
                acc.AccountComponent.SelectedTitleID = request.TitleID;
                return true;
            },
            out PersistedAccountData account);
        if (selected)
        {
            _conn.OnAccountVisualsUpdated();
        }

        _conn.Send(new SelectTitleResponse
        {
            CurrentTitleID = account.AccountComponent.SelectedTitleID,
            ResponseId = request.RequestId
        });
    }

    private void HandleSelectRibbonRequest(SelectRibbonRequest request)
    {
        bool selected = _accounts.TryUpdate(
            _conn.AccountId,
            AccountParts.Account,
            account =>
            {
                if (!account.AccountComponent.UnlockedRibbonIDs.Contains(request.RibbonID) && request.RibbonID != -1)
                {
                    return false;
                }
                account.AccountComponent.SelectedRibbonID = request.RibbonID;
                return true;
            },
            out _);
        if (!selected)
        {
            _conn.Send(new SelectRibbonResponse()
            {
                Success = false,
                ResponseId = request.RequestId,
            });
            return;
        }

        _conn.OnAccountVisualsUpdated();

        _conn.Send(new SelectRibbonResponse()
        {
            CurrentRibbonID = request.RibbonID,
            Success = true,
            ResponseId = request.RequestId,
        });
    }
}
