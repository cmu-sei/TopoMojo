// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Workspaces;

/// <summary>
/// Who may call each <c>WorkspaceController</c> action: the least-privileged caller the gate admits, and
/// the caller one step short of it. A worker's permission is the grant (<c>Permission.Editor</c> for
/// <c>CanEdit</c>, <c>Permission.Manager</c> for <c>CanManage</c>); the near miss holds the next weaker
/// permission on the same workspace, or the same permission on another one.
/// </summary>
public class WorkspaceGateTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string Blue = "blue";

    private const string Red = "red";

    private async Task<Data.Workspace> SeedWorkspace(string audience = "")
    {
        var workspace = TestData.Workspace(audience: audience);
        await Seed(workspace);
        return workspace;
    }

    private Task<TestActor> Worker(string workspaceId, Permission permission) =>
        Actor().WorkerOn(workspaceId, permission).SeedAsync(Ct);

    private static RestrictedChangedWorkspace Restricted(Data.Workspace workspace) => new()
    {
        Id = workspace.Id,
        Name = "Renamed",
        Description = workspace.Description,
        Author = workspace.Author,
        Audience = workspace.Audience,
    };

    private static ChangedWorkspace Privileged(Data.Workspace workspace) => new()
    {
        Id = workspace.Id,
        Name = "Renamed",
        Description = workspace.Description,
        Author = workspace.Author,
        Audience = workspace.Audience,
        TemplateScope = Blue,
        TemplateLimit = 9,
    };

    // W1 GET api/workspaces: AuthorizeAll() admits everyone; the `aud` filter needs the scope it names.

    [Fact]
    public async Task List_by_an_audience_the_caller_holds_returns_that_audience_only()
    {
        var blue = await SeedWorkspace(Blue);
        await SeedWorkspace("everyone");
        var caller = await Actor().WithScope(Blue).SeedAsync(Ct);

        var list = await Read<WorkspaceSummary[]>(await Client(caller).GetAsync($"api/workspaces?aud={Blue}", Ct));

        Assert.Equal([blue.Id], list.Select(w => w.Id));
    }

    [Fact]
    public async Task List_by_an_audience_the_caller_does_not_hold_is_a_validation_problem()
    {
        await SeedWorkspace(Red);
        var caller = await Actor().WithScope(Blue).SeedAsync(Ct);

        var response = await AssertRefused(
            HttpStatusCode.BadRequest, null, () => Client(caller).GetAsync($"api/workspaces?aud={Red}", Ct));

        await AssertValidationProblem("search", "ActorLacksAudienceScope", response);
    }

    // W2 GET api/workspace/{id}: CanEdit.

    [Fact]
    public async Task Load_is_allowed_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        var loaded = await Read<Models.Workspace>(await Client(editor).GetAsync($"api/workspace/{workspace.Id}", Ct));

        Assert.Equal(workspace.Id, loaded.Id);
    }

    [Fact]
    public async Task Load_is_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertForbidden(() => Client(viewer).GetAsync($"api/workspace/{workspace.Id}", Ct), workspace.Id);
    }

    [Fact]
    public async Task Load_is_forbidden_for_an_editor_of_another_workspace()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        var editor = await Worker(other.Id, Permission.Editor);

        await AssertForbidden(() => Client(editor).GetAsync($"api/workspace/{workspace.Id}", Ct), workspace.Id);
    }

    [Fact]
    public async Task Load_is_allowed_for_an_administrator_with_no_membership()
    {
        var workspace = await SeedWorkspace();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var response = await Client(admin).GetAsync($"api/workspace/{workspace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    // W3 POST api/workspace: IsCreator, or under the workspace limit.

    [Fact]
    public async Task Create_is_allowed_for_a_user_under_the_workspace_limit()
    {
        var user = await Actor().WithWorkspaceLimit(1).SeedAsync(Ct);

        var created = await Read<Models.Workspace>(
            await Client(user).PostAsync("api/workspace", Body(new NewWorkspace { Name = "Mine" }), Ct));

        Assert.True(await ReadBack(db => db.Workspaces.AnyAsync(w => w.Id == created.Id, Ct)));
    }

    [Fact]
    public async Task Create_is_allowed_for_a_creator_with_no_workspace_limit()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        var response = await Client(creator).PostAsync("api/workspace", Body(new NewWorkspace { Name = "Mine" }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Create_is_forbidden_for_a_user_at_the_workspace_limit()
    {
        var managed = await SeedWorkspace();
        var user = await Actor().WithWorkspaceLimit(1).WorkerOn(managed.Id, Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(user).PostAsync("api/workspace", Body(new NewWorkspace { Name = "Mine" }), Ct));
    }

    /// <summary>A caller with no user row is answered with a 500 by the workspace limit check.</summary>
    [Fact]
    public async Task Create_answers_a_caller_with_no_user_row_with_a_server_error()
    {
        var unregistered = await Actor().Unregistered().SeedAsync(Ct);

        await AssertRefused(
            HttpStatusCode.InternalServerError,
            "Error",
            () => Client(unregistered).PostAsync("api/workspace", Body(new NewWorkspace { Name = "Mine" }), Ct));
    }

    // W4 POST api/workspace/{id}/clone: CanEdit(id), then IsCreator or under the workspace limit.

    [Fact]
    public async Task Clone_is_allowed_for_a_user_under_the_workspace_limit()
    {
        var source = await SeedWorkspace();
        var user = await Actor().WithWorkspaceLimit(1).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        var clone = await Read<Models.Workspace>(await Client(user).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        Assert.True(await ReadBack(db => db.Workspaces.AnyAsync(w => w.Id == clone.Id, Ct)));
    }

    [Fact]
    public async Task Clone_is_allowed_for_a_creator_with_no_workspace_limit()
    {
        var source = await SeedWorkspace();
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        var response = await Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Clone_is_forbidden_for_a_user_at_the_workspace_limit()
    {
        var source = await SeedWorkspace();
        var user = await Actor().WithWorkspaceLimit(1).WorkerOn(source.Id, Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(user).PostAsync($"api/workspace/{source.Id}/clone", null, Ct), source.Id);
    }

    [Fact]
    public async Task Clone_is_forbidden_for_a_user_under_the_workspace_limit_who_cannot_edit_the_source()
    {
        var source = TestData.Workspace(challenge: TestData.Challenge(TestData.Question("hunter2")));
        await Seed(source);
        var stranger = await Actor().WithWorkspaceLimit(1).SeedAsync(Ct);

        await AssertForbidden(() => Client(stranger).PostAsync($"api/workspace/{source.Id}/clone", null, Ct), source.Id);
    }

    [Fact]
    public async Task Clone_is_forbidden_for_a_creator_who_cannot_edit_the_source()
    {
        var source = await SeedWorkspace();
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct), source.Id);
    }

    [Fact]
    public async Task Clone_is_forbidden_for_an_editor_with_no_workspace_limit_who_is_not_a_creator()
    {
        var source = await SeedWorkspace();
        var editor = await Actor().WithWorkspaceLimit(0).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        await AssertForbidden(() => Client(editor).PostAsync($"api/workspace/{source.Id}/clone", null, Ct), source.Id);
    }

    [Fact]
    public async Task Clone_is_forbidden_for_an_editor_at_the_workspace_limit()
    {
        var source = await SeedWorkspace();
        var managed = await SeedWorkspace();
        var editor = await Actor()
            .WithWorkspaceLimit(1)
            .WorkerOn(source.Id, Permission.Editor)
            .WorkerOn(managed.Id, Permission.Manager)
            .SeedAsync(Ct);

        await AssertForbidden(() => Client(editor).PostAsync($"api/workspace/{source.Id}/clone", null, Ct), source.Id);
    }

    [Fact]
    public async Task Clone_is_allowed_for_an_administrator_who_is_not_a_member()
    {
        var source = await SeedWorkspace();
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var clone = await Read<Models.Workspace>(await Client(administrator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        Assert.Equal(
            Permission.Manager,
            await ReadBack(db => db.Workers.Where(w => w.WorkspaceId == clone.Id && w.SubjectId == administrator.Id).Select(w => w.Permission).SingleAsync(Ct)));
    }

    // W5 PUT api/workspace: CanEdit(model.Id).

    [Fact]
    public async Task Update_is_allowed_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).PutAsync("api/workspace", Body(Restricted(workspace)), Ct));

        Assert.Equal("Renamed", await ReadBack(db => db.Workspaces.Where(w => w.Id == workspace.Id).Select(w => w.Name).SingleAsync(Ct)));
    }

    [Fact]
    public async Task Update_is_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertForbidden(() => Client(viewer).PutAsync("api/workspace", Body(Restricted(workspace)), Ct), workspace.Id);
    }

    // W6 PUT api/workspace/priv: IsAdmin.

    [Fact]
    public async Task Privileged_update_is_allowed_for_an_administrator()
    {
        var workspace = await SeedWorkspace();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(admin).PutAsync("api/workspace/priv", Body(Privileged(workspace)), Ct));

        Assert.Equal(Blue, await ReadBack(db => db.Workspaces.Where(w => w.Id == workspace.Id).Select(w => w.TemplateScope).SingleAsync(Ct)));
    }

    [Fact]
    public async Task Privileged_update_is_forbidden_for_a_creator_who_manages_the_workspace()
    {
        var workspace = await SeedWorkspace();
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(workspace.Id, Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).PutAsync("api/workspace/priv", Body(Privileged(workspace)), Ct), workspace.Id);
    }

    // W7 DELETE api/workspace/{id}: CanManage.

    [Fact]
    public async Task Delete_is_allowed_for_a_manager()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/workspace/{workspace.Id}", Ct));

        Assert.False(await ReadBack(db => db.Workspaces.AnyAsync(w => w.Id == workspace.Id, Ct)));
    }

    [Fact]
    public async Task Delete_is_forbidden_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        await AssertForbidden(() => Client(editor).DeleteAsync($"api/workspace/{workspace.Id}", Ct), workspace.Id);
    }

    [Fact]
    public async Task Delete_is_forbidden_for_a_manager_of_another_workspace()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        var manager = await Worker(other.Id, Permission.Manager);

        await AssertForbidden(() => Client(manager).DeleteAsync($"api/workspace/{workspace.Id}", Ct), workspace.Id);
    }

    // W8 GET api/workspace/{id}/isos: CanEdit.

    [Fact]
    public async Task Isos_are_allowed_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        var response = await Client(editor).GetAsync($"api/workspace/{workspace.Id}/isos", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Isos_are_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertForbidden(() => Client(viewer).GetAsync($"api/workspace/{workspace.Id}/isos", Ct), workspace.Id);
    }

    // W9 GET api/workspace/{id}/nets: CanEdit.

    [Fact]
    public async Task Nets_are_allowed_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        var response = await Client(editor).GetAsync($"api/workspace/{workspace.Id}/nets", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Nets_are_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertForbidden(() => Client(viewer).GetAsync($"api/workspace/{workspace.Id}/nets", Ct), workspace.Id);
    }

    // W10 GET api/workspace/{id}/stats: CanEdit.

    [Fact]
    public async Task Stats_are_allowed_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        var stats = await Read<WorkspaceStats>(await Client(editor).GetAsync($"api/workspace/{workspace.Id}/stats", Ct));

        Assert.Equal(workspace.Id, stats.Id);
    }

    [Fact]
    public async Task Stats_are_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertForbidden(() => Client(viewer).GetAsync($"api/workspace/{workspace.Id}/stats", Ct), workspace.Id);
    }

    // GET api/workspace/{id}/capacity: CanEdit; per-host figures for an administrator only.

    [Fact]
    public async Task Capacity_is_allowed_for_an_editor_without_the_per_host_figures()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        var capacity = await Read<WorkspaceCapacity>(await Client(editor).GetAsync($"api/workspace/{workspace.Id}/capacity", Ct));

        Assert.Equal(workspace.Id, capacity.WorkspaceId);
        Assert.Empty(capacity.Nodes);
        Assert.Equal(
            ((long?)null, (long?)null, (int?)null, (double?)null),
            (capacity.MemoryTotalMb, capacity.MemoryFreeMb, capacity.CpuCores, capacity.CpuUsagePercent));
    }

    [Fact]
    public async Task Capacity_holds_the_per_host_figures_for_an_administrator()
    {
        var workspace = await SeedWorkspace();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var capacity = await Read<WorkspaceCapacity>(await Client(admin).GetAsync($"api/workspace/{workspace.Id}/capacity", Ct));

        Assert.Equal(FakeHypervisor.CapacityNodeId, Assert.Single(capacity.Nodes).Id);
        Assert.Equal((65536L, 16), (capacity.MemoryTotalMb, capacity.CpuCores));
        Assert.NotNull(capacity.MemoryFreeMb);
        Assert.NotNull(capacity.CpuUsagePercent);
    }

    [Fact]
    public async Task Capacity_is_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Worker(workspace.Id, Permission.None);

        // The capacity read names no workspace, so the hypervisor half of the check can't apply here.
        await AssertForbidden(() => Client(viewer).GetAsync($"api/workspace/{workspace.Id}/capacity", Ct));
    }

    // W11 GET api/workspace/{id}/templates: CanEdit.

    [Fact]
    public async Task Templates_are_allowed_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        var response = await Client(editor).GetAsync($"api/workspace/{workspace.Id}/templates", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Templates_are_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertForbidden(() => Client(viewer).GetAsync($"api/workspace/{workspace.Id}/templates", Ct), workspace.Id);
    }

    // W12 DELETE api/workspace/{id}/games: CanEdit.

    [Fact]
    public async Task Kill_games_is_allowed_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(gamespace);
        var editor = await Worker(workspace.Id, Permission.Editor);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).DeleteAsync($"api/workspace/{workspace.Id}/games", Ct));

        Assert.False(await ReadBack(db => db.Gamespaces.AnyAsync(g => g.Id == gamespace.Id, Ct)));
    }

    [Fact]
    public async Task Kill_games_is_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(gamespace);
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertForbidden(() => Client(viewer).DeleteAsync($"api/workspace/{workspace.Id}/games", Ct), workspace.Id, gamespace.Id);
    }

    // W13 PUT api/workspace/{id}/invite: CanManage.

    [Fact]
    public async Task Invite_is_allowed_for_a_manager()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);

        var code = await Read<JoinCode>(await Client(manager).PutAsync($"api/workspace/{workspace.Id}/invite", null, Ct));

        Assert.Equal(code.Code, await ReadBack(db => db.Workspaces.Where(w => w.Id == workspace.Id).Select(w => w.ShareCode).SingleAsync(Ct)));
    }

    [Fact]
    public async Task Invite_is_forbidden_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        await AssertForbidden(() => Client(editor).PutAsync($"api/workspace/{workspace.Id}/invite", null, Ct), workspace.Id);
    }

    // W14 GET api/challenge/{id}: CanEdit.

    [Fact]
    public async Task Get_challenge_is_allowed_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        var response = await Client(editor).GetAsync($"api/challenge/{workspace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Get_challenge_is_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertForbidden(() => Client(viewer).GetAsync($"api/challenge/{workspace.Id}", Ct), workspace.Id);
    }

    // W15 PUT api/challenge/{id}: CanEdit.

    [Fact]
    public async Task Put_challenge_is_allowed_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).PutAsync($"api/challenge/{workspace.Id}", Body(TestData.Challenge(TestData.Question("changed"))), Ct));

        var stored = TestData.StoredChallenge(await ReadBack(db => db.Workspaces.SingleAsync(w => w.Id == workspace.Id, Ct)));
        Assert.Equal("changed", stored.Variants.Single().Sections.Single().Questions.Single().Answer);
    }

    [Fact]
    public async Task Put_challenge_is_forbidden_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertForbidden(
            () => Client(viewer).PutAsync($"api/challenge/{workspace.Id}", Body(TestData.Challenge(TestData.Question("changed"))), Ct),
            workspace.Id);
    }

    // W16 POST api/worker/{code}: the share code is the grant.

    [Fact]
    public async Task Become_worker_is_allowed_with_the_share_code()
    {
        var workspace = TestData.Workspace();
        workspace.ShareCode = TestData.NewId();
        await Seed(workspace);
        var caller = await Actor().SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(caller).PostAsync($"api/worker/{workspace.ShareCode}", null, Ct));

        Assert.True(await ReadBack(db => db.Workers.AnyAsync(w => w.WorkspaceId == workspace.Id && w.SubjectId == caller.Id, Ct)));
    }

    [Fact]
    public async Task Become_worker_with_a_code_no_workspace_holds_is_not_found()
    {
        // Data-row gate: the share code seeded on the workspace is the only grant; the caller sends another.
        var workspace = TestData.Workspace();
        workspace.ShareCode = TestData.NewId();
        await Seed(workspace);
        var caller = await Actor().SeedAsync(Ct);

        await AssertRefused(
            HttpStatusCode.BadRequest, "ResourceNotFound", () => Client(caller).PostAsync($"api/worker/{TestData.NewId()}", null, Ct), workspace.Id);
    }

    // W17 DELETE api/workspace/{id}/worker/{sid}: CanManage.

    [Fact]
    public async Task Remove_worker_is_allowed_for_a_manager()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);
        var editor = await Worker(workspace.Id, Permission.Editor);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/workspace/{workspace.Id}/worker/{editor.Id}", Ct));

        Assert.False(await ReadBack(db => db.Workers.AnyAsync(w => w.WorkspaceId == workspace.Id && w.SubjectId == editor.Id, Ct)));
    }

    [Fact]
    public async Task Remove_worker_is_forbidden_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);
        var other = await Worker(workspace.Id, Permission.Editor);

        await AssertForbidden(() => Client(editor).DeleteAsync($"api/workspace/{workspace.Id}/worker/{other.Id}", Ct), workspace.Id);
    }

    // Every gated route answers an unauthenticated request with 401.

    [Theory]
    [InlineData("GET", "api/workspaces")]
    [InlineData("GET", "api/workspace/{0}")]
    [InlineData("POST", "api/workspace")]
    [InlineData("POST", "api/workspace/{0}/clone")]
    [InlineData("PUT", "api/workspace")]
    [InlineData("PUT", "api/workspace/priv")]
    [InlineData("DELETE", "api/workspace/{0}")]
    [InlineData("GET", "api/workspace/{0}/isos")]
    [InlineData("GET", "api/workspace/{0}/nets")]
    [InlineData("GET", "api/workspace/{0}/stats")]
    [InlineData("GET", "api/workspace/{0}/templates")]
    [InlineData("GET", "api/workspace/{0}/capacity")]
    [InlineData("DELETE", "api/workspace/{0}/games")]
    [InlineData("PUT", "api/workspace/{0}/invite")]
    [InlineData("GET", "api/challenge/{0}")]
    [InlineData("PUT", "api/challenge/{0}")]
    [InlineData("POST", "api/worker/{0}")]
    [InlineData("DELETE", "api/workspace/{0}/worker/{0}")]
    [InlineData("GET", "api/workspace-favorites")]
    [InlineData("PUT", "api/workspace-favorite/{0}")]
    [InlineData("DELETE", "api/workspace-favorite/{0}")]
    public async Task Every_workspace_route_refuses_an_anonymous_caller(string method, string route)
    {
        var workspace = await SeedWorkspace();
        using var request = new HttpRequestMessage(new HttpMethod(method), string.Format(route, workspace.Id));

        await AssertRefused(HttpStatusCode.Unauthorized, null, () => Client().SendAsync(request, Ct), workspace.Id);
    }
}
