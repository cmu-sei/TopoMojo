// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Gamespaces;

/// <summary>
/// Who may call each <c>GamespaceController</c> action: the least-privileged caller the gate admits, and
/// the caller one step short of it. A player holds Permission None unless the gate asks for Manager; a near
/// miss holds the very membership the gate reads, on another gamespace of the same workspace.
/// </summary>
public class GamespaceControllerGateTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string Audience = "blue";

    /// <summary>A gamespace on the same workspace as <paramref name="workspace"/>, for a near miss's own membership.</summary>
    private async Task<Data.Gamespace> SiblingOf(Data.Workspace workspace)
    {
        var sibling = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(sibling);
        return sibling;
    }

    [Fact]
    public async Task Preview_is_allowed_for_a_caller_whose_scope_matches_the_workspace_audience()
    {
        var workspace = TestData.Workspace(audience: Audience);
        await Seed(workspace);
        var caller = await Actor().WithScope(Audience).SeedAsync(Ct);

        var state = await Read<GameState>(await Client(caller).GetAsync($"api/preview/{workspace.Id}", Ct));

        Assert.Equal(workspace.Name, state.Name);
    }

    [Fact]
    public async Task Preview_is_allowed_for_a_worker_whose_scope_does_not_match()
    {
        var workspace = TestData.Workspace(audience: Audience);
        await Seed(workspace);
        var worker = await Actor().WithScope("red").WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        var response = await Client(worker).GetAsync($"api/preview/{workspace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Preview_is_forbidden_for_a_caller_holding_another_scope()
    {
        var workspace = TestData.Workspace(audience: Audience);
        await Seed(workspace);
        var caller = await Actor().WithScope("red").SeedAsync(Ct);

        await AssertForbidden(() => Client(caller).GetAsync($"api/preview/{workspace.Id}", Ct), workspace.Id);
    }

    [Fact]
    public async Task Load_is_allowed_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var state = await Read<GameState>(await Client(player).GetAsync($"api/gamespace/{gamespace.Id}", Ct));

        Assert.Equal(gamespace.Id, state.Id);
    }

    [Fact]
    public async Task Load_is_allowed_for_the_gamespace_agent_holding_its_grader_key()
    {
        string graderKey = $"grader-{TestData.Short()}";
        var (_, gamespace) = await SeedGamespace(graderKey: graderKey);

        var response = await ApiKeyClient(graderKey).GetAsync($"api/gamespace/{gamespace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Load_is_forbidden_for_a_player_of_another_gamespace()
    {
        var (workspace, gamespace) = await SeedGamespace();
        var sibling = await SiblingOf(workspace);
        var player = await Actor().PlayerOn(sibling.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).GetAsync($"api/gamespace/{gamespace.Id}", Ct), gamespace.Id);
    }

    [Fact]
    public async Task Load_is_forbidden_for_the_agent_of_another_gamespace()
    {
        string graderKey = $"grader-{TestData.Short()}";
        var (workspace, gamespace) = await SeedGamespace();
        var sibling = TestData.Gamespace(workspace, managerId: TestData.NewId(), graderKey: graderKey);
        await Seed(sibling);

        await AssertForbidden(() => ApiKeyClient(graderKey).GetAsync($"api/gamespace/{gamespace.Id}", Ct), gamespace.Id);
    }

    [Fact]
    public async Task Load_challenge_is_allowed_for_an_observer_whose_scope_matches_the_audience()
    {
        var (_, gamespace) = await SeedGamespace(audience: Audience);
        var observer = await Actor().WithRole(UserRole.Observer).WithScope(Audience).SeedAsync(Ct);

        var spec = await Read<ChallengeSpec>(await Client(observer).GetAsync($"api/gamespace/{gamespace.Id}/challenge", Ct));

        Assert.Equal("answer", Assert.Single(Assert.Single(spec.Challenge.Sections).Questions).Answer);
    }

    [Fact]
    public async Task Load_challenge_is_forbidden_for_an_observer_holding_another_scope()
    {
        var (_, gamespace) = await SeedGamespace(audience: Audience);
        var observer = await Actor().WithRole(UserRole.Observer).WithScope("red").SeedAsync(Ct);

        await AssertForbidden(() => Client(observer).GetAsync($"api/gamespace/{gamespace.Id}/challenge", Ct), gamespace.Id);
    }

    [Fact]
    public async Task Load_challenge_is_forbidden_for_a_managing_player_with_the_audience_scope()
    {
        var (_, gamespace) = await SeedGamespace(audience: Audience);
        var manager = await Actor().WithRole(UserRole.Builder).WithScope(Audience).PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(manager).GetAsync($"api/gamespace/{gamespace.Id}/challenge", Ct), gamespace.Id);
    }

    [Fact]
    public async Task Load_progress_is_allowed_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var progress = await Read<ChallengeProgressView>(await Client(player).GetAsync($"api/gamespace/{gamespace.Id}/challenge/progress", Ct));

        Assert.Equal(gamespace.Id, progress.Id);
    }

    [Fact]
    public async Task Load_progress_is_forbidden_for_a_player_of_another_gamespace()
    {
        var (workspace, gamespace) = await SeedGamespace();
        var sibling = await SiblingOf(workspace);
        var player = await Actor().PlayerOn(sibling.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).GetAsync($"api/gamespace/{gamespace.Id}/challenge/progress", Ct), gamespace.Id);
    }

    [Fact]
    public async Task Register_is_allowed_for_a_caller_whose_scope_matches_the_audience()
    {
        var workspace = TestData.Workspace(audience: Audience);
        await Seed(workspace);
        var caller = await Actor().WithScope(Audience).SeedAsync(Ct);

        var state = await Read<GameState>(await Client(caller).PostAsync("api/gamespace", Body(TestData.Registration(workspace.Id)), Ct));

        Assert.Equal(caller.Id, state.ManagerId);
    }

    [Fact]
    public async Task Register_is_forbidden_for_a_caller_holding_another_scope()
    {
        var workspace = TestData.Workspace(audience: Audience);
        await Seed(workspace);
        var caller = await Actor().WithScope("red").SeedAsync(Ct);

        await AssertForbidden(
            () => Client(caller).PostAsync("api/gamespace", Body(TestData.Registration(workspace.Id)), Ct),
            workspace.Id);
    }

    [Fact]
    public async Task Update_is_allowed_for_a_managing_player()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        var expiration = TestData.HoursFromNow(3);

        var response = await Client(manager).PutAsync("api/gamespace", Body(new ChangedGamespace { Id = gamespace.Id, ExpirationTime = expiration }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(expiration, (await StoredGamespace(gamespace.Id)).ExpirationTime);
    }

    [Fact]
    public async Task Update_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(
            () => Client(player).PutAsync("api/gamespace", Body(new ChangedGamespace { Id = gamespace.Id, ExpirationTime = gamespace.ExpirationTime.AddHours(1) }), Ct),
            gamespace.Id);
    }

    [Fact]
    public async Task Start_is_allowed_for_a_managing_player()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/start", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Single(Hypervisor.CallsTo(nameof(TopoMojo.Hypervisor.IHypervisorService.Deploy), gamespace.Id));
    }

    [Fact]
    public async Task Start_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).PostAsync($"api/gamespace/{gamespace.Id}/start", null, Ct), gamespace.Id);
    }

    [Fact]
    public async Task Start_is_forbidden_for_the_manager_of_another_gamespace()
    {
        var (workspace, gamespace) = await SeedGamespace();
        var sibling = await SiblingOf(workspace);
        var manager = await Actor().PlayerOn(sibling.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/start", null, Ct), gamespace.Id);
    }

    [Fact]
    public async Task Stop_is_allowed_for_a_managing_player()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/stop", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Single(Hypervisor.CallsTo(nameof(TopoMojo.Hypervisor.IHypervisorService.DeleteAll), gamespace.Id));
    }

    [Fact]
    public async Task Stop_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).PostAsync($"api/gamespace/{gamespace.Id}/stop", null, Ct), gamespace.Id);
    }

    [Fact]
    public async Task Complete_is_allowed_for_a_managing_player()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/complete", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.True((await StoredGamespace(gamespace.Id)).HasEnded);
    }

    [Fact]
    public async Task Complete_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).PostAsync($"api/gamespace/{gamespace.Id}/complete", null, Ct), gamespace.Id);
    }

    [Fact]
    public async Task Grade_is_allowed_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).PostAsync("api/gamespace/grade", Body(TestData.Submission(gamespace.Id, 0, "wrong")), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Grade_is_allowed_for_the_gamespace_agent_holding_its_grader_key()
    {
        string graderKey = $"grader-{TestData.Short()}";
        var (_, gamespace) = await SeedGamespace(graderKey: graderKey);

        var response = await ApiKeyClient(graderKey).PostAsync("api/gamespace/grade", Body(TestData.Submission(gamespace.Id, 0, "wrong")), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Grade_is_forbidden_for_a_player_of_another_gamespace()
    {
        var (workspace, gamespace) = await SeedGamespace();
        var sibling = await SiblingOf(workspace);
        var player = await Actor().PlayerOn(sibling.Id).SeedAsync(Ct);

        await AssertForbidden(
            () => Client(player).PostAsync("api/gamespace/grade", Body(TestData.Submission(gamespace.Id, 0, "wrong")), Ct),
            gamespace.Id);
    }

    [Fact]
    public async Task Grade_is_forbidden_for_the_agent_of_another_gamespace()
    {
        string graderKey = $"grader-{TestData.Short()}";
        var (workspace, gamespace) = await SeedGamespace();
        var sibling = TestData.Gamespace(workspace, managerId: TestData.NewId(), graderKey: graderKey);
        await Seed(sibling);

        await AssertForbidden(
            () => ApiKeyClient(graderKey).PostAsync("api/gamespace/grade", Body(TestData.Submission(gamespace.Id, 0, "wrong")), Ct),
            gamespace.Id);
    }

    [Fact]
    public async Task Regrade_is_allowed_for_a_managing_player()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/regrade", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Regrade_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).PostAsync($"api/gamespace/{gamespace.Id}/regrade", null, Ct), gamespace.Id);
    }

    [Fact]
    public async Task Audit_is_allowed_for_a_managing_player()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var submissions = await Read<SectionSubmission[]>(await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/audit", null, Ct));

        Assert.Empty(submissions);
    }

    [Fact]
    public async Task Audit_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).PostAsync($"api/gamespace/{gamespace.Id}/audit", null, Ct), gamespace.Id);
    }

    [Fact]
    public async Task Delete_is_allowed_for_a_player_without_permissions_when_reset_is_allowed()
    {
        var (_, gamespace) = await SeedGamespace(allowReset: true);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).DeleteAsync($"api/gamespace/{gamespace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Null(await StoredGamespace(gamespace.Id));
    }

    [Fact]
    public async Task Delete_is_forbidden_for_a_player_of_another_gamespace()
    {
        var (workspace, gamespace) = await SeedGamespace(allowReset: true);
        var sibling = await SiblingOf(workspace);
        var player = await Actor().PlayerOn(sibling.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).DeleteAsync($"api/gamespace/{gamespace.Id}", Ct), gamespace.Id);
    }

    [Fact]
    public async Task Invite_is_allowed_for_a_managing_player()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var code = await Read<JoinCode>(await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/invite", null, Ct));

        Assert.Equal(gamespace.Id, code.Id);
    }

    [Fact]
    public async Task Invite_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).PostAsync($"api/gamespace/{gamespace.Id}/invite", null, Ct), gamespace.Id);
    }

    [Fact]
    public async Task Remove_player_is_allowed_for_a_managing_player()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(manager).DeleteAsync($"api/gamespace/{gamespace.Id}/player/{player.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Null(await ReadBack(db => db.Players.FindAsync([player.Id, gamespace.Id], Ct).AsTask()));
    }

    [Fact]
    public async Task Remove_player_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        var other = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).DeleteAsync($"api/gamespace/{gamespace.Id}/player/{other.Id}", Ct), gamespace.Id);
    }

    [Fact]
    public async Task Players_is_allowed_for_a_player_without_permissions()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var players = await Read<Player[]>(await Client(player).GetAsync($"api/players/{gamespace.Id}", Ct));

        Assert.Equal(player.Id, Assert.Single(players).SubjectId);
    }

    [Fact]
    public async Task Players_is_forbidden_for_a_player_of_another_gamespace()
    {
        var (workspace, gamespace) = await SeedGamespace();
        var sibling = await SiblingOf(workspace);
        var player = await Actor().PlayerOn(sibling.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).GetAsync($"api/players/{gamespace.Id}", Ct), gamespace.Id);
    }
}
