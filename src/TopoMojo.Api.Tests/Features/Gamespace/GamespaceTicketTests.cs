// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Gamespaces;

/// <summary>
/// <c>POST api/gamespace/{id}/ticket</c>: an administrator gets a one-time ticket that signs in as one of
/// the gamespace's players.
/// </summary>
public class GamespaceTicketTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private static string TicketRoute(string gamespaceId, string subjectId = null) =>
        subjectId is null
            ? $"api/gamespace/{gamespaceId}/ticket"
            : $"api/gamespace/{gamespaceId}/ticket?subjectId={subjectId}";

    private Task<HttpResponseMessage> RequestTicket(HttpClient client, string gamespaceId, string subjectId = null) =>
        client.PostAsync(TicketRoute(gamespaceId, subjectId), null, Ct);

    private async Task<string> Ticket(string gamespaceId, string subjectId = null)
    {
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var result = await Read<OneTimeTicketResult>(await RequestTicket(Client(administrator), gamespaceId, subjectId));
        return result.Ticket;
    }

    /// <summary>A gamespace with a manager-player and a second player, each of whom also plays a gamespace of their own.</summary>
    private async Task<(Data.Gamespace Gamespace, TestActor Manager, Data.Gamespace ManagersOwn, TestActor Player, Data.Gamespace PlayersOwn)> SeedTeam(bool started = true)
    {
        var (_, gamespace) = await SeedGamespace(started: started);
        var (_, managersOwn) = await SeedGamespace();
        var (_, playersOwn) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).PlayerOn(managersOwn.Id).SeedAsync(Ct);
        var player = await Actor().PlayerOn(gamespace.Id).PlayerOn(playersOwn.Id).SeedAsync(Ct);

        return (gamespace, manager, managersOwn, player, playersOwn);
    }

    private Task<HttpResponseMessage> LoadWithTicket(string gamespaceId, string ticket) =>
        NewClient().GetAsync($"api/gamespace/{gamespaceId}?access_token={ticket}", Ct);

    [Fact]
    public async Task Ticket_without_a_subject_signs_in_as_the_manager_player()
    {
        var (gamespace, _, managersOwn, _, _) = await SeedTeam();

        var response = await LoadWithTicket(managersOwn.Id, await Ticket(gamespace.Id));

        Assert.Equal(managersOwn.Id, (await Read<GameState>(response)).Id);
    }

    [Fact]
    public async Task Ticket_for_a_named_player_signs_in_as_that_player()
    {
        var (gamespace, _, _, player, playersOwn) = await SeedTeam();

        var response = await LoadWithTicket(playersOwn.Id, await Ticket(gamespace.Id, player.Id));

        Assert.Equal(playersOwn.Id, (await Read<GameState>(response)).Id);
    }

    [Fact]
    public async Task Ticket_without_a_subject_signs_in_as_the_only_player_when_none_is_manager()
    {
        var (_, gamespace) = await SeedGamespace();
        var (_, playersOwn) = await SeedGamespace();
        await Actor().PlayerOn(gamespace.Id).PlayerOn(playersOwn.Id).SeedAsync(Ct);

        var response = await LoadWithTicket(playersOwn.Id, await Ticket(gamespace.Id));

        Assert.Equal(playersOwn.Id, (await Read<GameState>(response)).Id);
    }

    /// <summary>An integration may send a player to the launchpoint before the gamespace is started.</summary>
    [Fact]
    public async Task Ticket_is_given_for_a_gamespace_not_yet_started()
    {
        var (gamespace, _, managersOwn, _, _) = await SeedTeam(started: false);

        var response = await LoadWithTicket(managersOwn.Id, await Ticket(gamespace.Id));

        Assert.Equal(managersOwn.Id, (await Read<GameState>(response)).Id);
    }

    [Fact]
    public async Task Ticket_creates_nothing()
    {
        var (gamespace, _, _, _, _) = await SeedTeam();
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string before = await DatabaseDigest();

        await AssertStatus(HttpStatusCode.OK, await RequestTicket(Client(administrator), gamespace.Id));

        Assert.Equal(before, await DatabaseDigest());
    }

    [Fact]
    public async Task Ticket_opens_the_gamespaces_vm_console_and_not_another_gamespaces()
    {
        var (workspace, gamespace) = await SeedGamespace();
        var (otherWorkspace, other) = await SeedGamespace();
        var template = TestData.Template(workspace.Id);
        var otherTemplate = TestData.Template(otherWorkspace.Id);
        await Seed(template, otherTemplate);
        var vm = Hypervisor.AddVm(template.Name, gamespace.Id);
        var otherVm = Hypervisor.AddVm(otherTemplate.Name, other.Id);
        await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var console = await Read<VmConsole>(await NewClient().GetAsync($"api/vm-console/{vm.Id}?access_token={await Ticket(gamespace.Id)}", Ct));
        Assert.Equal(vm.Id, console.Id);

        var response = await NewClient().GetAsync($"api/vm-console/{otherVm.Id}?access_token={await Ticket(gamespace.Id)}", Ct);
        await AssertStatus(HttpStatusCode.Forbidden, response);
    }

    // Who may ask

    [Fact]
    public async Task Ticket_is_refused_to_the_gamespaces_manager()
    {
        var manager = await Actor().SeedAsync(Ct);
        var workspace = TestData.Workspace();
        var gamespace = TestData.Gamespace(workspace, managerId: manager.Id);
        await Seed(workspace, gamespace);
        await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => RequestTicket(Client(manager), gamespace.Id), gamespace.Id);
    }

    [Fact]
    public async Task Ticket_is_refused_to_the_manager_player_for_a_teammate()
    {
        var (gamespace, manager, _, player, _) = await SeedTeam();

        await AssertForbidden(() => RequestTicket(Client(manager), gamespace.Id, player.Id), gamespace.Id);
    }

    [Fact]
    public async Task Ticket_is_refused_to_a_player()
    {
        var (gamespace, _, _, player, _) = await SeedTeam();

        await AssertForbidden(() => RequestTicket(Client(player), gamespace.Id), gamespace.Id);
    }

    [Fact]
    public async Task Ticket_is_refused_to_a_stranger()
    {
        var (gamespace, _, _, _, _) = await SeedTeam();
        var stranger = await Actor().SeedAsync(Ct);

        await AssertForbidden(() => RequestTicket(Client(stranger), gamespace.Id), gamespace.Id);
    }

    [Fact]
    public async Task Ticket_is_refused_to_the_gamespaces_grader_key()
    {
        string key = TestData.NewId();
        var (_, gamespace) = await SeedGamespace(graderKey: key);
        await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => RequestTicket(ApiKeyClient(key), gamespace.Id), gamespace.Id);
    }

    // What it refuses

    [Fact]
    public async Task Ticket_is_refused_for_a_subject_that_is_not_a_player()
    {
        var (gamespace, _, _, _, _) = await SeedTeam();
        var stranger = await Actor().SeedAsync(Ct);
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.BadRequest, "ResourceNotFound", () => RequestTicket(Client(administrator), gamespace.Id, stranger.Id), gamespace.Id);
    }

    [Fact]
    public async Task Ticket_is_refused_for_a_gamespace_without_players()
    {
        var (_, gamespace) = await SeedGamespace();
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.BadRequest, "ResourceNotFound", () => RequestTicket(Client(administrator), gamespace.Id), gamespace.Id);
    }

    [Fact]
    public async Task Ticket_without_a_subject_is_refused_when_no_player_is_manager_and_there_are_several()
    {
        var (_, gamespace) = await SeedGamespace();
        await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.BadRequest, "ResourceNotFound", () => RequestTicket(Client(administrator), gamespace.Id), gamespace.Id);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Ticket_is_refused_for_a_gamespace_that_has_ended(bool ended, bool expired)
    {
        var (_, gamespace) = await SeedGamespace(ended: ended, expired: expired);
        await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.BadRequest, "GamespaceIsExpired", () => RequestTicket(Client(administrator), gamespace.Id), gamespace.Id);
    }
}
