// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Web;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Gamespaces;

/// <summary>
/// <c>POST api/gamespace</c>: what a registration stores (the manager, the players, the challenge copied from
/// the chosen variant, the expiration), what it returns, and the launch ticket it mints.
/// </summary>
public class GamespaceRegistrationTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    /// <summary>The audience every user's scope holds (<c>Core:DefaultUserScope</c>).</summary>
    private const string Everyone = "everyone";

    private async Task<Data.Workspace> SeedWorkspace(ChallengeSpec challenge = null, int durationMinutes = 0)
    {
        var workspace = TestData.Workspace(audience: Everyone, challenge: challenge, durationMinutes: durationMinutes);
        await Seed(workspace);
        return workspace;
    }

    private Task<GameState> Register(TestActor caller, GamespaceRegistration registration) =>
        Register(Client(caller), registration);

    private static async Task<GameState> Register(System.Net.Http.HttpClient client, GamespaceRegistration registration) =>
        await Read<GameState>(await client.PostAsync("api/gamespace", Body(registration), Ct));

    /// <summary>The one-time ticket a registration's launch url carries (<c>?t=</c>).</summary>
    private static string LaunchTicket(GameState state) =>
        HttpUtility.ParseQueryString(new Uri(state.LaunchpointUrl).Query)["t"];

    private Task<Data.Gamespace> StoredWithPlayers(string id) =>
        ReadBack(db => db.Gamespaces.Include(g => g.Players).Include(g => g.Workspace).SingleOrDefaultAsync(g => g.Id == id, Ct));

    [Fact]
    public async Task Register_stores_a_gamespace_the_caller_manages()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);

        var state = await Register(caller, TestData.Registration(workspace.Id));

        var stored = await StoredWithPlayers(state.Id);
        Assert.Equal((workspace.Id, caller.Id, caller.Name), (stored.WorkspaceId, stored.ManagerId, stored.ManagerName));
        Assert.Empty(stored.Players);
        Assert.False(stored.HasStarted);
    }

    [Fact]
    public async Task Register_counts_a_launch_on_the_workspace()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);

        await Register(caller, TestData.Registration(workspace.Id));

        Assert.Equal(workspace.LaunchCount + 1, (await ReadBack(db => db.Workspaces.SingleAsync(w => w.Id == workspace.Id, Ct))).LaunchCount);
    }

    [Fact]
    public async Task Register_returns_the_callers_active_gamespace_instead_of_a_second()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        var existing = TestData.Gamespace(workspace, managerId: caller.Id);
        await Seed(existing);

        var state = await Register(caller, TestData.Registration(workspace.Id));

        Assert.Equal(existing.Id, state.Id);
        Assert.Equal(1, await ReadBack(db => db.Gamespaces.CountAsync(g => g.WorkspaceId == workspace.Id, Ct)));
    }

    [Fact]
    public async Task Register_copies_the_chosen_variant_with_the_requested_points_and_attempts()
    {
        var challenge = new ChallengeSpec
        {
            Text = "Challenge",
            Variants = [TestData.Variant(TestData.Question("first")), TestData.Variant(TestData.Question("second"))]
        };
        var workspace = await SeedWorkspace(challenge);
        var caller = await Actor().SeedAsync(Ct);
        var registration = TestData.Registration(workspace.Id);
        registration.Variant = 2;
        registration.Points = 250;
        registration.MaxAttempts = 3;

        var state = await Register(caller, registration);

        var stored = await StoredGamespace(state.Id);
        var spec = TestData.StoredChallenge(stored);
        Assert.Equal((1, 250, 3), (stored.Variant, spec.MaxPoints, spec.MaxAttempts));
        Assert.Equal("second", Assert.Single(Assert.Single(spec.Challenge.Sections).Questions).Answer);
    }

    [Fact]
    public async Task Register_clamps_a_variant_beyond_the_last_to_the_last()
    {
        var challenge = new ChallengeSpec
        {
            Variants = [TestData.Variant(TestData.Question("first")), TestData.Variant(TestData.Question("second"))]
        };
        var workspace = await SeedWorkspace(challenge);
        var caller = await Actor().SeedAsync(Ct);
        var registration = TestData.Registration(workspace.Id);
        registration.Variant = 9;

        var state = await Register(caller, registration);

        Assert.Equal(1, (await StoredGamespace(state.Id)).Variant);
    }

    [Fact]
    public async Task Register_stores_the_grader_key_hashed()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        var registration = TestData.Registration(workspace.Id);
        registration.GraderKey = "grader-key-1";

        var state = await Register(caller, registration);

        // SHA-256 of "grader-key-1", as lowercase hex.
        Assert.Equal("3a555314e03eaed4f534234e9289931c6621726c1fe899f9e4a29f46944b51c3", (await StoredGamespace(state.Id)).GraderKey);
    }

    [Fact]
    public async Task Register_expires_after_the_workspace_duration_when_the_caller_has_no_limit()
    {
        var workspace = await SeedWorkspace(durationMinutes: 30);
        var caller = await Actor().SeedAsync(Ct);
        var before = DateTimeOffset.UtcNow;

        var state = await Register(caller, TestData.Registration(workspace.Id));

        var expiration = (await StoredGamespace(state.Id)).ExpirationTime;
        Assert.InRange(expiration, before.AddMinutes(30), DateTimeOffset.UtcNow.AddMinutes(30));
    }

    [Fact]
    public async Task Register_expires_after_the_default_duration_when_neither_sets_one()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        var before = DateTimeOffset.UtcNow;

        var state = await Register(caller, TestData.Registration(workspace.Id));

        var expiration = (await StoredGamespace(state.Id)).ExpirationTime;
        Assert.InRange(expiration, before.AddMinutes(120), DateTimeOffset.UtcNow.AddMinutes(120));
    }

    [Fact]
    public async Task Register_caps_the_requested_minutes_at_the_callers_maximum()
    {
        var workspace = await SeedWorkspace(durationMinutes: 300);
        var caller = await Actor().WithGamespaceMaxMinutes(45).SeedAsync(Ct);
        var registration = TestData.Registration(workspace.Id);
        registration.MaxMinutes = 90;
        var before = DateTimeOffset.UtcNow;

        var state = await Register(caller, registration);

        var expiration = (await StoredGamespace(state.Id)).ExpirationTime;
        Assert.InRange(expiration, before.AddMinutes(45), DateTimeOffset.UtcNow.AddMinutes(45));
    }

    [Fact]
    public async Task Register_caps_a_requested_expiration_beyond_the_maximum()
    {
        var workspace = await SeedWorkspace(durationMinutes: 60);
        var caller = await Actor().SeedAsync(Ct);
        var registration = TestData.Registration(workspace.Id);
        registration.ExpirationTime = DateTimeOffset.UtcNow.AddDays(3);
        var before = DateTimeOffset.UtcNow;

        var state = await Register(caller, registration);

        var expiration = (await StoredGamespace(state.Id)).ExpirationTime;
        Assert.InRange(expiration, before.AddMinutes(60), DateTimeOffset.UtcNow.AddMinutes(60));
    }

    [Fact]
    public async Task Register_refuses_a_caller_at_its_gamespace_limit()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        var caller = await Actor().WithGamespaceLimit(1).SeedAsync(Ct);
        await Seed(TestData.Gamespace(other, managerId: caller.Id));

        await AssertRefused(
            HttpStatusCode.BadRequest,
            "ClientGamespaceLimitReached",
            () => Client(caller).PostAsync("api/gamespace", Body(TestData.Registration(workspace.Id)), Ct),
            workspace.Id);
    }

    [Fact]
    public async Task Register_counts_only_started_unfinished_gamespaces_toward_the_limit()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        var caller = await Actor().WithGamespaceLimit(1).SeedAsync(Ct);
        await Seed(
            TestData.Gamespace(other, managerId: caller.Id, started: false),
            TestData.Gamespace(other, managerId: caller.Id, ended: true));

        var response = await Client(caller).PostAsync("api/gamespace", Body(TestData.Registration(workspace.Id)), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Register_with_start_deploys_the_workspace_templates_and_marks_the_start()
    {
        var workspace = await SeedWorkspace();
        var template = TestData.Template(workspace.Id);
        await Seed(template);
        var caller = await Actor().SeedAsync(Ct);
        var registration = TestData.Registration(workspace.Id);
        registration.StartGamespace = true;

        var state = await Register(caller, registration);

        Assert.Equal([$"{template.Name}#{state.Id}"], Hypervisor.VmsTagged(state.Id).Select(v => v.Name));
        Assert.True((await StoredGamespace(state.Id)).HasStarted);
    }

    [Fact]
    public async Task Register_with_start_deploys_a_workspace_whose_challenge_has_no_variants()
    {
        var workspace = await SeedWorkspace(new ChallengeSpec { Variants = [] });
        var template = TestData.Template(workspace.Id);
        await Seed(template);
        var caller = await Actor().SeedAsync(Ct);
        var registration = TestData.Registration(workspace.Id);
        registration.StartGamespace = true;

        var response = await Client(caller).PostAsync("api/gamespace", Body(registration), Ct);
        await AssertStatus(HttpStatusCode.OK, response);
        var state = await Read<GameState>(response);

        Assert.Equal([$"{template.Name}#{state.Id}"], Hypervisor.VmsTagged(state.Id).Select(v => v.Name));
        Assert.Null(TestData.StoredChallenge(await StoredGamespace(state.Id)).Challenge);
    }

    [Fact]
    public async Task Register_returns_a_launch_url_on_the_request_host()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);

        var state = await Register(caller, TestData.Registration(workspace.Id));

        Assert.StartsWith("http://localhost/lp?t=", state.LaunchpointUrl);
        Assert.EndsWith($"&g={state.Id}", state.LaunchpointUrl);
    }

    [Fact]
    public async Task Register_makes_the_first_named_player_a_manager_and_the_rest_players()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string first = TestData.NewId();
        string second = TestData.NewId();

        var state = await Register(caller, TestData.Registration(workspace.Id, TestData.RegistrationPlayer(first), TestData.RegistrationPlayer(second)));

        var stored = await StoredWithPlayers(state.Id);
        Assert.Equal(caller.Id, stored.ManagerId);
        Assert.Equal(
            [(first, TopoMojo.Permission.Manager), (second, TopoMojo.Permission.None)],
            stored.Players.OrderBy(p => p.Permission == TopoMojo.Permission.Manager ? 0 : 1).Select(p => (p.SubjectId, p.Permission)));
        Assert.Equal(2, stored.PlayerCount);
    }

    [Fact]
    public async Task Register_naming_another_user_is_refused_for_a_non_administrator()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        var other = await Actor().SeedAsync(Ct);

        await AssertForbidden(() => Client(caller).PostAsync(
            "api/gamespace", Body(TestData.Registration(workspace.Id, TestData.RegistrationPlayer(other.Id))), Ct));
    }

    [Fact]
    public async Task Register_naming_a_player_with_an_active_gamespace_is_refused_for_a_non_administrator()
    {
        var workspace = await SeedWorkspace();
        var player = await Actor().SeedAsync(Ct);
        await Seed(TestData.Gamespace(workspace, managerId: player.Id));
        var caller = await Actor().SeedAsync(Ct);

        await AssertForbidden(() => Client(caller).PostAsync(
            "api/gamespace", Body(TestData.Registration(workspace.Id, TestData.RegistrationPlayer(player.Id))), Ct));
    }

    [Theory]
    [InlineData(UserRole.Observer)]
    [InlineData(UserRole.Creator)]
    [InlineData(UserRole.Builder)]
    public async Task Register_naming_another_user_is_refused_for_a_role_below_administrator(UserRole role)
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().WithRole(role).SeedAsync(Ct);

        await AssertForbidden(() => Client(caller).PostAsync(
            "api/gamespace", Body(TestData.Registration(workspace.Id, TestData.RegistrationPlayer(TestData.NewId()))), Ct));
    }

    [Fact]
    public async Task Register_naming_another_user_is_refused_for_a_service_account_that_is_not_an_administrator()
    {
        var workspace = await SeedWorkspace();
        string clientId = $"client-{TestData.Short()}";
        await Actor().AsServiceAccount(clientId).SeedAsync(Ct);

        await AssertForbidden(() => TokenClient($"client_id={clientId}").PostAsync(
            "api/gamespace", Body(TestData.Registration(workspace.Id, TestData.RegistrationPlayer(TestData.NewId()))), Ct));
    }

    /// <summary>Every named player is checked, not only the first.</summary>
    [Fact]
    public async Task Register_naming_the_caller_and_another_user_is_refused_for_a_non_administrator()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        var registration = TestData.Registration(
            workspace.Id, TestData.RegistrationPlayer(caller.Id), TestData.RegistrationPlayer(TestData.NewId()));

        await AssertForbidden(() => Client(caller).PostAsync("api/gamespace", Body(registration), Ct));
    }

    [Fact]
    public async Task Register_naming_only_the_caller_is_allowed()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);

        var state = await Register(caller, TestData.Registration(workspace.Id, TestData.RegistrationPlayer(caller.Id, caller.Name)));

        var stored = await StoredWithPlayers(state.Id);
        Assert.Equal([caller.Id], stored.Players.Select(p => p.SubjectId));
    }

    /// <summary>
    /// The launch ticket of an administrator's registration signs in as the first named player: it loads a
    /// gamespace only that player plays.
    /// </summary>
    [Fact]
    public async Task Register_by_an_administrator_naming_others_mints_a_ticket_for_the_first_named_player()
    {
        var workspace = await SeedWorkspace();
        var (_, firstPlayersOwn) = await SeedGamespace();
        var first = await Actor().PlayerOn(firstPlayersOwn.Id).SeedAsync(Ct);
        var second = await Actor().SeedAsync(Ct);
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var state = await Register(administrator, TestData.Registration(
            workspace.Id, TestData.RegistrationPlayer(first.Id), TestData.RegistrationPlayer(second.Id)));

        var response = await NewClient().GetAsync($"api/gamespace/{firstPlayersOwn.Id}?access_token={LaunchTicket(state)}", Ct);
        Assert.Equal(firstPlayersOwn.Id, (await Read<GameState>(response)).Id);
    }

    /// <summary>A team registered again by an administrator gets back the active gamespace its player holds.</summary>
    [Fact]
    public async Task Register_by_an_administrator_naming_a_player_returns_that_players_active_gamespace()
    {
        var workspace = await SeedWorkspace();
        var player = await Actor().SeedAsync(Ct);
        var theirs = TestData.Gamespace(workspace, managerId: player.Id);
        await Seed(theirs);
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var state = await Register(administrator, TestData.Registration(workspace.Id, TestData.RegistrationPlayer(player.Id)));

        Assert.Equal((theirs.Id, player.Id), (state.Id, state.ManagerId));
    }

    [Fact]
    public async Task Register_without_players_mints_no_ticket()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        var state = await Register(caller, TestData.Registration(workspace.Id));

        var response = await NewClient().GetAsync($"api/gamespace/{state.Id}?access_token={LaunchTicket(state)}", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    /// <summary>A gamespace id given as the resource to register is answered with a 500.</summary>
    [Fact]
    public async Task Register_answers_a_gamespace_id_as_the_resource_with_a_server_error()
    {
        var (_, gamespace) = await SeedGamespace(audience: Everyone);
        var caller = await Actor().SeedAsync(Ct);

        await AssertRefused(
            HttpStatusCode.InternalServerError,
            "Error",
            () => Client(caller).PostAsync("api/gamespace", Body(TestData.Registration(gamespace.Id)), Ct),
            gamespace.Id);
    }

    [Fact]
    public async Task Register_refuses_a_resource_that_does_not_exist()
    {
        var caller = await Actor().SeedAsync(Ct);

        var response = await Client(caller).PostAsync("api/gamespace", Body(TestData.Registration(TestData.NewId())), Ct);

        await AssertValidationProblem("model", "ResourceNotFound", response);
    }

    [Fact]
    public async Task Register_is_allowed_on_an_everyone_workspace_for_a_caller_with_no_scope()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);

        var response = await Client(caller).PostAsync("api/gamespace", Body(TestData.Registration(workspace.Id)), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.Deploy), workspace.Id));
    }
}
