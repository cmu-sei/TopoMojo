// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Gamespaces;

/// <summary>
/// Starting, stopping, completing, extending and deleting a gamespace: what each stores and what each asks
/// the hypervisor to do.
/// </summary>
public class GamespaceLifecycleTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private async Task<TestActor> ManagerOf(Data.Gamespace gamespace) =>
        await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

    [Fact]
    public async Task Start_deploys_the_shared_and_matching_variant_templates_tagged_with_the_gamespace()
    {
        var (workspace, gamespace) = await SeedGamespace(started: false);
        var shared = TestData.Template(workspace.Id, name: "shared");
        var mine = TestData.Template(workspace.Id, name: "mine_v1");
        mine.Variant = 1;
        var other = TestData.Template(workspace.Id, name: "other_v2");
        other.Variant = 2;
        await Seed(shared, mine, other);
        var manager = await ManagerOf(gamespace);

        var state = await Read<GameState>(await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/start", null, Ct));

        Assert.Equal(
            [$"mine#{gamespace.Id}", $"shared#{gamespace.Id}"],
            Hypervisor.VmsTagged(gamespace.Id).Select(v => v.Name).Order());
        Assert.Equal(["mine", "shared"], state.Vms.Select(v => v.Name));
    }

    [Fact]
    public async Task Start_marks_the_start_time_once_the_vms_are_found()
    {
        var (workspace, gamespace) = await SeedGamespace(started: false);
        await Seed(TestData.Template(workspace.Id));
        var manager = await ManagerOf(gamespace);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/start", null, Ct));

        Assert.True((await StoredGamespace(gamespace.Id)).HasStarted);
    }

    [Fact]
    public async Task Start_expands_replicas_with_numbered_names()
    {
        var (workspace, gamespace) = await SeedGamespace(started: false);
        var template = TestData.Template(workspace.Id, name: "node");
        template.Replicas = 2;
        await Seed(template);
        var manager = await ManagerOf(gamespace);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/start", null, Ct));

        Assert.Equal([$"node_1#{gamespace.Id}", $"node_2#{gamespace.Id}"], Hypervisor.VmsTagged(gamespace.Id).Select(v => v.Name).Order());
    }

    [Fact]
    public async Task Start_does_not_deploy_an_expired_gamespace()
    {
        var (workspace, gamespace) = await SeedGamespace(started: false, expired: true);
        await Seed(TestData.Template(workspace.Id));
        var manager = await ManagerOf(gamespace);

        var response = await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/start", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.Deploy), gamespace.Id));
    }

    [Fact]
    public async Task Stop_deletes_the_gamespace_vms_and_keeps_the_row()
    {
        var (_, gamespace) = await SeedGamespace();
        Hypervisor.AddVm("kali", gamespace.Id);
        var manager = await ManagerOf(gamespace);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/stop", null, Ct));

        Assert.Empty(Hypervisor.VmsTagged(gamespace.Id));
        Assert.NotNull(await StoredGamespace(gamespace.Id));
    }

    [Fact]
    public async Task Complete_ends_an_active_gamespace_and_leaves_its_vms()
    {
        var (_, gamespace) = await SeedGamespace();
        Hypervisor.AddVm("kali", gamespace.Id);
        var manager = await ManagerOf(gamespace);

        var state = await Read<GameState>(await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/complete", null, Ct));

        Assert.False(state.IsActive);
        Assert.True((await StoredGamespace(gamespace.Id)).HasEnded);
        Assert.Single(Hypervisor.VmsTagged(gamespace.Id));
    }

    [Fact]
    public async Task Complete_leaves_an_unstarted_gamespace_unended()
    {
        var (_, gamespace) = await SeedGamespace(started: false);
        var manager = await ManagerOf(gamespace);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/complete", null, Ct));

        Assert.False((await StoredGamespace(gamespace.Id)).HasEnded);
    }

    [Fact]
    public async Task Update_sets_any_expiration_the_manager_asks_for()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await ManagerOf(gamespace);
        var expiration = TestData.HoursFromNow(24 * 30);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).PutAsync("api/gamespace", Body(new ChangedGamespace { Id = gamespace.Id, ExpirationTime = expiration }), Ct));

        Assert.Equal(expiration, (await StoredGamespace(gamespace.Id)).ExpirationTime);
    }

    [Fact]
    public async Task Delete_removes_the_row_and_the_vms()
    {
        var (_, gamespace) = await SeedGamespace(allowReset: true);
        Hypervisor.AddVm("kali", gamespace.Id);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(player).DeleteAsync($"api/gamespace/{gamespace.Id}", Ct));

        Assert.Null(await StoredGamespace(gamespace.Id));
        Assert.Empty(Hypervisor.VmsTagged(gamespace.Id));
    }

    /// <summary>A player's delete of a gamespace that allows no reset deletes its VMs, keeps the row, and answers 400.</summary>
    [Fact]
    public async Task Delete_without_reset_deletes_the_vms_and_answers_action_forbidden()
    {
        var (_, gamespace) = await SeedGamespace(allowReset: false);
        Hypervisor.AddVm("kali", gamespace.Id);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).DeleteAsync($"api/gamespace/{gamespace.Id}", Ct);

        await AssertError(HttpStatusCode.BadRequest, "ActionForbidden", response);
        Assert.NotNull(await StoredGamespace(gamespace.Id));
        Assert.Empty(Hypervisor.VmsTagged(gamespace.Id));
    }

    [Fact]
    public async Task Delete_without_reset_is_allowed_for_an_administrator()
    {
        var (_, gamespace) = await SeedGamespace(allowReset: false);
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var response = await Client(administrator).DeleteAsync($"api/gamespace/{gamespace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Null(await StoredGamespace(gamespace.Id));
    }

    [Fact]
    public async Task Load_hides_the_challenge_before_the_start()
    {
        var (_, gamespace) = await SeedGamespace(started: false);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var state = await Read<GameState>(await Client(player).GetAsync($"api/gamespace/{gamespace.Id}", Ct));

        Assert.Null(state.Challenge);
    }

    [Fact]
    public async Task Load_shows_the_active_section_without_answers_once_started()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var state = await Read<GameState>(await Client(player).GetAsync($"api/gamespace/{gamespace.Id}", Ct));

        var question = Assert.Single(state.Challenge.Questions);
        Assert.Equal(("What is answer?", null, 100), (question.Text, question.Answer, (int)question.Weight));
    }

    [Fact]
    public async Task Load_lists_the_gamespace_vms_without_their_tags()
    {
        var (workspace, gamespace) = await SeedGamespace();
        await Seed(TestData.Template(workspace.Id, name: "kali"));
        var vm = Hypervisor.AddVm("kali", gamespace.Id);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var state = await Read<GameState>(await Client(player).GetAsync($"api/gamespace/{gamespace.Id}", Ct));

        var listed = Assert.Single(state.Vms);
        Assert.Equal((vm.Id, "kali", gamespace.Id, true), (listed.Id, listed.Name, listed.IsolationId, listed.IsRunning));
    }

    [Fact]
    public async Task Load_leaves_out_vms_of_hidden_templates()
    {
        var (workspace, gamespace) = await SeedGamespace();
        var hidden = TestData.Template(workspace.Id, name: "server");
        hidden.IsHidden = true;
        await Seed(hidden);
        Hypervisor.AddVm("server", gamespace.Id);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var state = await Read<GameState>(await Client(player).GetAsync($"api/gamespace/{gamespace.Id}", Ct));

        Assert.Empty(state.Vms);
    }
}
