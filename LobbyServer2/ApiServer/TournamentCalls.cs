#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CentralServer.LobbyServer.Chat;

namespace CentralServer.ApiServer;

/// <summary>
/// Sends players' commands to the <c>Tournament</c> bot to the service that runs the tournament, as calls to its
/// token's webhook (<see cref="WebhookSender.CallAsync"/>): one type for each command, each with the tournament and the
/// player who sent it.
/// </summary>
public sealed class TournamentCalls(WebhookSender sender) : ITournamentCalls
{
    public const string RegisterType = "tournament.register";
    public const string AddPlayersType = "tournament.addPlayers";
    public const string RemovePlayersType = "tournament.removePlayers";
    public const string StatusType = "tournament.status";
    public const string WithdrawType = "tournament.withdraw";

    public sealed record TournamentModel(Guid Id, string Name);

    public sealed record PlayerModel(long AccountId, string Handle);

    /// <summary><c>tournament.status</c> and <c>tournament.withdraw</c></summary>
    public sealed record CommandData(TournamentModel Tournament, PlayerModel Player);

    /// <summary><c>tournament.register</c>: the team, with the player as its captain</summary>
    public sealed record RegisterData(TournamentModel Tournament, PlayerModel Player, string TeamName);

    /// <summary><c>tournament.addPlayers</c> and <c>tournament.removePlayers</c>: each player once</summary>
    public sealed record PlayersData(
        TournamentModel Tournament,
        PlayerModel Player,
        IReadOnlyList<PlayerModel> Players);

    public async Task<TournamentCallResult> CallAsync(
        Tournament tournament,
        TournamentPlayer player,
        TournamentCommand command)
    {
        if (tournament.Owner is not { } owner)
        {
            throw new ArgumentException($"Tournament {tournament.Id} is an admin's: it has no one to call");
        }

        TournamentModel about = new(tournament.Id, tournament.Name);
        PlayerModel by = Model(player);
        (string type, object data) = command.Kind switch
        {
            TournamentCommandKind.Register => (RegisterType, new RegisterData(about, by, command.TeamName!)),
            TournamentCommandKind.AddPlayers => (AddPlayersType, Players(about, by, command)),
            TournamentCommandKind.RemovePlayers => (RemovePlayersType, Players(about, by, command)),
            TournamentCommandKind.Status => (StatusType, new CommandData(about, by)),
            TournamentCommandKind.Withdraw => (WithdrawType, (object)new CommandData(about, by)),
            _ => throw new ArgumentOutOfRangeException(nameof(command), command.Kind, null),
        };

        WebhookCallResult result = await sender.CallAsync(owner.Id, type, data);
        return new TournamentCallResult(
            result.Outcome switch
            {
                WebhookCallOutcome.Done => TournamentCallOutcome.Done,
                WebhookCallOutcome.Refused => TournamentCallOutcome.Refused,
                _ => TournamentCallOutcome.NotReached,
            },
            result.Message);
    }

    private static PlayersData Players(TournamentModel tournament, PlayerModel player, TournamentCommand command) =>
        new(tournament, player, (command.Players ?? []).Select(Model).ToList());

    private static PlayerModel Model(TournamentPlayer player) => new(player.AccountId, player.Handle);
}
