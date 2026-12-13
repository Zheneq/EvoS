using System.Security.Claims;
using CentralServer.ApiServer;
using CentralServer.LobbyServer.Gamemode;
using EvoS.Framework.DataAccess;
using EvoS.Framework.DataAccess.Daos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Tests.Lib;
using Xunit.Abstractions;
using static CentralServer.ApiServer.GameTypeBlockController;

namespace Tests;

/// <summary>
/// Tests for the admin API's per-player block handlers, called directly with services of the test's own: a
/// <see cref="GameTypeAvailabilityManager"/> over a <see cref="RecordingClientNotifier"/>, and one player in an
/// in-memory account DAO.
/// </summary>
public class GameTypeBlockControllerTest : EvosTest
{
    private readonly AccountDao _accounts = DB.CreateInMemory().AccountDao;
    private readonly GameTypeAvailabilityManager _availability = new(new RecordingClientNotifier(), TestSubTypeFiles.Catalog());
    private readonly long _player = TestIds.Next();
    private readonly long _noSuchPlayer = TestIds.Next();

    private static readonly ClaimsPrincipal Admin = new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.Name, "admin"),
        new Claim(ClaimTypes.NameIdentifier, "1"),
    ]));

    public GameTypeBlockControllerTest(ITestOutputHelper output) : base(output)
    {
        _accounts.CreateAccount(TestAccountHelper.MakeAccount(_player, $"blocked{_player}", 1500, 0, "elo"));
    }

    private GameTypeBlockRequest Request(string source, string reason, DisableFlags flags)
    {
        return new GameTypeBlockRequest { accountId = _player, source = source, reason = reason, flags = (int)flags };
    }

    private IResult Add(GameTypeBlockRequest request) => AddBlock(request, Admin, _availability, _accounts);

    private IResult Edit(GameTypeBlockRequest request) => EditBlock(request, Admin, _availability, _accounts);

    private IResult Lift(long accountId, string source)
    {
        return LiftBlock(new LiftGameTypeBlockRequest { accountId = accountId, source = source }, Admin, _availability, _accounts);
    }

    private List<GameTypeAvailabilityManager.BlockInfo> Blocks() => _availability.GetBlocks(_player).ToList();

    // ---- List ----

    [Fact]
    public void GetBlocks_ListsThePlayersBlocks()
    {
        _availability.Block(_player, "MatchEvent", "a tournament match", DisableFlags.Games | DisableFlags.GroupManagement);

        IResult result = GetBlocks(_player, Admin, _availability, _accounts);

        GameTypeBlockModel block = Assert.Single(Assert.IsType<Ok<GameTypeBlocksResponse>>(result).Value!.blocks);
        Assert.Equal("MatchEvent", block.source);
        Assert.Equal("a tournament match", block.reason);
        Assert.Equal((int)(DisableFlags.Games | DisableFlags.GroupManagement), block.flags);
    }

    [Fact]
    public void GetBlocks_NoSuchPlayer_NotFound()
    {
        Assert.IsType<NotFound<ApiServer.ErrorResponseModel>>(GetBlocks(_noSuchPlayer, Admin, _availability, _accounts));
    }

    // ---- Add ----

    [Fact]
    public void AddBlock_SetsTheBlock()
    {
        Assert.IsType<Ok>(Add(Request("admin", "wait for the event", DisableFlags.Games)));

        Assert.Equal([new GameTypeAvailabilityManager.BlockInfo("admin", "wait for the event", DisableFlags.Games)], Blocks());
    }

    // An event's block, say: the admin is told to edit it instead
    [Fact]
    public void AddBlock_SourceTaken_ConflictAndKeepsTheBlock()
    {
        _availability.Block(_player, "MatchEvent", "a tournament match", DisableFlags.Games);

        IResult result = Add(Request("MatchEvent", "an admin's block", DisableFlags.GroupManagement));

        Assert.Contains("Edit", Assert.IsType<Conflict<ApiServer.ErrorResponseModel>>(result).Value.message);
        Assert.Equal([new GameTypeAvailabilityManager.BlockInfo("MatchEvent", "a tournament match", DisableFlags.Games)], Blocks());
    }

    [Theory]
    [InlineData("", "a reason", 1)]
    [InlineData(" ", "a reason", 1)]
    [InlineData(null, "a reason", 1)]
    [InlineData("admin", "", 1)]
    [InlineData("admin", null, 1)]
    [InlineData("admin", "a reason", 0)]
    [InlineData("admin", "a reason", -1)]
    [InlineData("admin", "a reason", 4)] // no flag has this bit
    [InlineData("admin", "a reason", 5)]
    public void AddAndEditBlock_Invalid_BadRequestAndSetNothing(string? source, string? reason, int flags)
    {
        _availability.Block(_player, "admin", "wait for the event", DisableFlags.Games);
        GameTypeBlockRequest request = new() { accountId = _player, source = source, reason = reason, flags = flags };

        Assert.IsType<BadRequest<ApiServer.ErrorResponseModel>>(Add(request));
        Assert.IsType<BadRequest<ApiServer.ErrorResponseModel>>(Edit(request));

        Assert.Equal([new GameTypeAvailabilityManager.BlockInfo("admin", "wait for the event", DisableFlags.Games)], Blocks());
    }

    [Fact]
    public void AddBlock_NoSuchPlayer_NotFoundAndSetsNothing()
    {
        GameTypeBlockRequest request = Request("admin", "wait for the event", DisableFlags.Games);
        request.accountId = _noSuchPlayer;

        Assert.IsType<NotFound<ApiServer.ErrorResponseModel>>(Add(request));

        Assert.Empty(_availability.GetBlocks(_noSuchPlayer));
    }

    // ---- Edit ----

    [Fact]
    public void EditBlock_ReplacesTheBlock()
    {
        _availability.Block(_player, "MatchEvent", "a tournament match", DisableFlags.Games | DisableFlags.GroupManagement);

        Assert.IsType<Ok>(Edit(Request("MatchEvent", "group fixed by an admin", DisableFlags.Games)));

        Assert.Equal([new GameTypeAvailabilityManager.BlockInfo("MatchEvent", "group fixed by an admin", DisableFlags.Games)], Blocks());
    }

    // Lifted since the admin's list was loaded: not set again
    [Fact]
    public void EditBlock_NoSuchBlock_NotFoundAndSetsNothing()
    {
        IResult result = Edit(Request("MatchEvent", "group fixed by an admin", DisableFlags.Games));

        Assert.Contains("lifted already", Assert.IsType<NotFound<ApiServer.ErrorResponseModel>>(result).Value.message);
        Assert.Empty(Blocks());
    }

    // ---- Lift ----

    [Fact]
    public void LiftBlock_LiftsThatBlockOnly()
    {
        _availability.Block(_player, "MatchEvent", "a tournament match", DisableFlags.Games);
        _availability.Block(_player, "admin", "wait for the event", DisableFlags.GroupManagement);

        Assert.IsType<Ok>(Lift(_player, "MatchEvent"));

        Assert.Equal([new GameTypeAvailabilityManager.BlockInfo("admin", "wait for the event", DisableFlags.GroupManagement)], Blocks());
    }

    [Fact]
    public void LiftBlock_NoSuchBlock_NotFound()
    {
        IResult result = Lift(_player, "MatchEvent");

        Assert.Contains("lifted already", Assert.IsType<NotFound<ApiServer.ErrorResponseModel>>(result).Value.message);
    }

    [Fact]
    public void LiftBlock_NoSource_BadRequest()
    {
        Assert.IsType<BadRequest<ApiServer.ErrorResponseModel>>(Lift(_player, " "));
    }

    [Fact]
    public void LiftBlock_NoSuchPlayer_NotFound()
    {
        _availability.Block(_noSuchPlayer, "MatchEvent", "a tournament match", DisableFlags.Games);

        Assert.IsType<NotFound<ApiServer.ErrorResponseModel>>(Lift(_noSuchPlayer, "MatchEvent"));

        Assert.Single(_availability.GetBlocks(_noSuchPlayer));
    }

    // ---- Auth ----

    [Fact]
    public void NoAdminIdentity_Unauthorized()
    {
        ClaimsPrincipal anonymous = new(new ClaimsIdentity());
        _availability.Block(_player, "MatchEvent", "a tournament match", DisableFlags.Games);

        Assert.IsType<UnauthorizedHttpResult>(GetBlocks(_player, anonymous, _availability, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(AddBlock(Request("admin", "a reason", DisableFlags.Games), anonymous, _availability, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(EditBlock(Request("MatchEvent", "a reason", DisableFlags.Games), anonymous, _availability, _accounts));
        Assert.IsType<UnauthorizedHttpResult>(LiftBlock(new LiftGameTypeBlockRequest { accountId = _player, source = "MatchEvent" }, anonymous, _availability, _accounts));

        Assert.Equal([new GameTypeAvailabilityManager.BlockInfo("MatchEvent", "a tournament match", DisableFlags.Games)], Blocks());
    }
}
