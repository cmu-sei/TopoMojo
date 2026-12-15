// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Gamespaces;

/// <summary>
/// Joining a gamespace: invitation codes, joining with one as a signed-in user or anonymously, and the
/// player list a manager reads and trims.
/// </summary>
public class GamespacePlayerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private async Task<string> InviteCode(Data.Gamespace gamespace)
    {
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        var code = await Read<JoinCode>(await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/invite", null, Ct));
        return code.Code;
    }

    private Task<Data.Player[]> StoredPlayers(string gamespaceId) =>
        ReadBack(db => db.Players.Where(p => p.GamespaceId == gamespaceId).ToArrayAsync(Ct));

    [Fact]
    public async Task Become_player_with_a_code_adds_the_caller_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        string code = await InviteCode(gamespace);
        var joiner = await Actor().SeedAsync(Ct);

        var response = await Client(joiner).PostAsync($"api/player/{code}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var joined = Assert.Single(await StoredPlayers(gamespace.Id), p => p.SubjectId == joiner.Id);
        Assert.Equal((joiner.Name, TopoMojo.Permission.None), (joined.SubjectName, joined.Permission));
    }

    [Fact]
    public async Task Become_player_twice_keeps_one_row()
    {
        var (_, gamespace) = await SeedGamespace();
        string code = await InviteCode(gamespace);
        var joiner = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(joiner).PostAsync($"api/player/{code}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Single(await StoredPlayers(gamespace.Id), p => p.SubjectId == joiner.Id);
    }

    [Fact]
    public async Task Become_player_refuses_a_code_that_was_never_issued()
    {
        var (_, gamespace) = await SeedGamespace();
        var joiner = await Actor().SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.BadRequest, "InvalidInvitation", () => Client(joiner).PostAsync($"api/player/{TestData.NewId()}", null, Ct), gamespace.Id);
    }

    /// <summary>The cache key an invitation is filed under, given as a code, is answered with a 500.</summary>
    [Fact]
    public async Task Become_player_answers_the_invitation_cache_key_as_a_code_with_a_server_error()
    {
        var (_, gamespace) = await SeedGamespace();
        await InviteCode(gamespace);
        var joiner = await Actor().SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(joiner).PostAsync($"api/player/in:{gamespace.Id}", null, Ct), gamespace.Id);
    }

    [Fact]
    public async Task A_new_invitation_retires_the_previous_code()
    {
        var (_, gamespace) = await SeedGamespace();
        string first = await InviteCode(gamespace);
        await InviteCode(gamespace);
        var joiner = await Actor().SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.BadRequest, "InvalidInvitation", () => Client(joiner).PostAsync($"api/player/{first}", null, Ct), gamespace.Id);
    }

    [Fact]
    public async Task Enlist_adds_an_anonymous_player_named_by_a_fresh_token()
    {
        var (_, gamespace) = await SeedGamespace();
        string code = await InviteCode(gamespace);

        var enlistment = await Read<Enlistment>(await NewClient().PutAsync("api/player/enlist", Body(new Enlistee { Code = code, SubjectName = "Guest" }), Ct));

        Assert.Equal(gamespace.Id, enlistment.GamespaceId);
        var joined = Assert.Single(await StoredPlayers(gamespace.Id), p => p.SubjectId == enlistment.Token);
        Assert.Equal(("Guest", TopoMojo.Permission.None), (joined.SubjectName, joined.Permission));
    }

    [Fact]
    public async Task Enlist_mints_a_ticket_that_signs_in_as_the_anonymous_player()
    {
        var (_, gamespace) = await SeedGamespace();
        string code = await InviteCode(gamespace);
        var enlistment = await Read<Enlistment>(await NewClient().PutAsync("api/player/enlist", Body(new Enlistee { Code = code }), Ct));

        var state = await Read<GameState>(await NewClient().GetAsync($"api/gamespace/{gamespace.Id}?access_token={enlistment.Token}", Ct));

        Assert.Equal(gamespace.Id, state.Id);
    }

    [Fact]
    public async Task Enlist_refuses_a_code_that_was_never_issued()
    {
        var (_, gamespace) = await SeedGamespace();

        await AssertRefused(
            HttpStatusCode.BadRequest,
            "InvalidInvitation",
            () => NewClient().PutAsync("api/player/enlist", Body(new Enlistee { Code = TestData.NewId() }), Ct),
            gamespace.Id);
    }

    [Fact]
    public async Task Players_lists_every_player_with_its_permission()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var players = await Read<Player[]>(await Client(player).GetAsync($"api/players/{gamespace.Id}", Ct));

        Assert.Equal(
            [(manager.Id, true), (player.Id, false)],
            players.OrderBy(p => p.IsManager ? 0 : 1).Select(p => (p.SubjectId, p.IsManager)));
    }

    [Fact]
    public async Task Remove_player_leaves_the_other_players()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        var removed = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/gamespace/{gamespace.Id}/player/{removed.Id}", Ct));

        Assert.Equal([manager.Id], (await StoredPlayers(gamespace.Id)).Select(p => p.SubjectId));
    }

    [Fact]
    public async Task Remove_player_of_someone_not_playing_changes_nothing()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).DeleteAsync($"api/gamespace/{gamespace.Id}/player/{TestData.NewId()}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Single(await StoredPlayers(gamespace.Id));
    }
}
