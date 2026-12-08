// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using Xunit;
using User = TopoMojo.Api.Models.User;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// Each step of <see cref="TestActorBuilder"/> produces exactly the caller it promises, as the real claims
/// transformation and the real gates see it. <c>GET api/user</c> answers a caller's own id with the
/// <c>Actor</c> the controllers read, so it shows the claims directly.
/// </summary>
public class TestActorTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    [Fact]
    public async Task A_seeded_actor_is_seen_with_its_role_scope_and_limits()
    {
        var actor = await Actor()
            .WithRole(UserRole.Creator)
            .WithScope("blue red")
            .WithWorkspaceLimit(2)
            .WithGamespaceLimit(3)
            .WithGamespaceMaxMinutes(45)
            .WithCleanupGraceMinutes(5)
            .SeedAsync(Ct);

        var me = await Read<User>(await Client(actor).GetAsync("api/user", Ct));

        Assert.Equal(
            (actor.Id, actor.Name, UserRole.Creator, "blue red", 2, 3, 45, 5),
            (me.Id, me.Name, me.Role, me.Scope, me.WorkspaceLimit, me.GamespaceLimit, me.GamespaceMaxMinutes, me.GamespaceCleanupGraceMinutes));
    }

    [Fact]
    public async Task An_actor_with_no_steps_is_a_plain_user()
    {
        var actor = await Actor().SeedAsync(Ct);

        var me = await Read<User>(await Client(actor).GetAsync("api/user", Ct));

        Assert.Equal((UserRole.User, "", 0, 0), (me.Role, me.Scope, me.WorkspaceLimit, me.GamespaceLimit));
    }

    [Fact]
    public async Task An_unregistered_actor_is_a_plain_user_with_no_row()
    {
        var actor = await Actor().WithRole(UserRole.Administrator).Unregistered().SeedAsync(Ct);

        var me = await Read<User>(await Client(actor).GetAsync("api/user", Ct));

        Assert.Equal((actor.Id, UserRole.User), (me.Id, me.Role));
        Assert.Null(await ReadBack(db => db.Users.FindAsync([actor.Id], Ct).AsTask()));
    }

    [Fact]
    public async Task A_service_account_is_resolved_by_its_client_id()
    {
        string clientId = $"svc-{TestData.Short()}";
        var account = await Actor().WithRole(UserRole.Creator).AsServiceAccount(clientId).SeedAsync(Ct);

        var me = await Read<User>(await TokenClient($"client_id={clientId}").GetAsync("api/user", Ct));

        Assert.Equal((account.Id, UserRole.Creator), (me.Id, me.Role));
    }

    [Fact]
    public async Task A_worker_step_seeds_the_membership_a_workspace_gate_reads()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        var response = await Client(editor).GetAsync($"api/workspace/{workspace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task A_player_step_seeds_the_membership_a_gamespace_gate_reads()
    {
        var workspace = TestData.Workspace();
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(workspace, gamespace);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).GetAsync($"api/players/{gamespace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    /// <summary>An actor with no grant is refused a gated read (the denial the near misses build on).</summary>
    [Fact]
    public async Task An_actor_with_no_membership_is_refused_a_workspace()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var stranger = await Actor().SeedAsync(Ct);

        await AssertForbidden(() => Client(stranger).GetAsync($"api/workspace/{workspace.Id}", Ct), workspace.Id);
    }
}
