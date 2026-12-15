// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;
using HypervisorVm = TopoMojo.Hypervisor.Vm;

namespace TopoMojo.Api.Tests.Features.Vm;

/// <summary>
/// A gamespace VM whose template is hidden (a grading server, a flag host) is reachable only by
/// administrators and observers whose scope holds the workspace's audience, on every VM route, and its
/// events don't go to the gamespace channel players listen on.
/// </summary>
public class HiddenVmTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string Audience = "hidden-vm-observers";

    private sealed record Scene(Data.Workspace Workspace, Data.Gamespace Gamespace, HypervisorVm Visible, HypervisorVm Hidden, TestActor Player);

    /// <summary>A gamespace with a visible template <c>web</c> and a hidden one <c>grader</c>, both deployed.</summary>
    private async Task<Scene> SeedScene(string hiddenTemplate = "grader", string hiddenVm = "grader", int variant = 0)
    {
        var workspace = TestData.Workspace(audience: Audience);
        var web = TestData.Template(workspace.Id, name: "web");
        var grader = TestData.Template(workspace.Id, name: hiddenTemplate);
        grader.IsHidden = true;
        grader.Variant = variant;
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(workspace, web, grader, gamespace);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        return new Scene(workspace, gamespace, Hypervisor.AddVm("web", gamespace.Id), Hypervisor.AddVm(hiddenVm, gamespace.Id), player);
    }

    /// <summary>Every VM route a player reaches, as a request for one VM.</summary>
    public static TheoryData<string> Routes() => ["load", "stop", "delete-op", "delete", "change", "answer", "isos", "nets", "console"];

    private Task<HttpResponseMessage> Send(HttpClient client, string route, HypervisorVm vm) => route switch
    {
        "load" => client.GetAsync($"api/vm/{vm.Id}", Ct),
        "stop" => client.PutAsync("api/vm", Body(new VmOperation { Id = vm.Id, Type = VmOperationType.Stop }), Ct),
        "delete-op" => client.PutAsync("api/vm", Body(new VmOperation { Id = vm.Id, Type = VmOperationType.Delete }), Ct),
        "delete" => client.DeleteAsync($"api/vm/{vm.Id}", Ct),
        "change" => client.PutAsync($"api/vm/{vm.Id}/change", Body(new VmKeyValue { Key = "iso", Value = "" }), Ct),
        "answer" => client.PutAsync($"api/vm/{vm.Id}/answer", Body(new VmAnswer { QuestionId = "q1", ChoiceKey = "1" }), Ct),
        "isos" => client.GetAsync($"api/vm/{vm.Id}/isos", Ct),
        "nets" => client.GetAsync($"api/vm/{vm.Id}/nets", Ct),
        "console" => client.GetAsync($"api/vm-console/{vm.Id}", Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(route))
    };

    private void PrepareConsole(HypervisorVm vm) =>
        Hypervisor.SetConsole(vm.Id, TestData.VmConsole(vm, "https://hypervisor.test"));

    /// <summary>
    /// The request reached <paramref name="vm"/>: a read returns it, and an action makes the hypervisor call the
    /// route maps to, for that VM (or, for the option lists, its gamespace); a stop leaves it off and a delete
    /// removes it.
    /// </summary>
    private async Task AssertReached(string route, HttpResponseMessage response, HypervisorVm vm, string gamespaceId)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {(int)response.StatusCode}");

        if (route is "load" or "console")
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            Assert.Equal(vm.Id, body.RootElement.GetProperty("id").GetString());
            return;
        }

        if (route is "stop")
            Assert.Equal(VmPowerState.Off, Hypervisor.VmsTagged(gamespaceId).Single(v => v.Id == vm.Id).State);

        if (route is "delete" or "delete-op")
            Assert.DoesNotContain(Hypervisor.VmsTagged(gamespaceId), v => v.Id == vm.Id);

        var (method, key) = route switch
        {
            "stop" or "delete-op" => ("ChangeState", vm.Id),
            "delete" => ("Delete", vm.Id),
            "change" => ("ChangeConfiguration", vm.Id),
            "answer" => ("Answer", vm.Id),
            "isos" => ("GetVmIsoOptions", gamespaceId),
            "nets" => ("GetVmNetOptions", gamespaceId),
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };

        Assert.NotEmpty(Hypervisor.CallsTo(method, key));
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_player_is_refused_a_hidden_vm(string route)
    {
        var scene = await SeedScene();
        PrepareConsole(scene.Hidden);

        await AssertForbidden(() => Send(Client(scene.Player), route, scene.Hidden));

        Assert.Single(Hypervisor.VmsTagged(scene.Gamespace.Id), v => v.Id == scene.Hidden.Id && v.State == VmPowerState.Running);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_player_still_reaches_a_visible_vm_in_the_same_gamespace(string route)
    {
        var scene = await SeedScene();
        PrepareConsole(scene.Visible);

        var response = await Send(Client(scene.Player), route, scene.Visible);

        await AssertReached(route, response, scene.Visible, scene.Gamespace.Id);
    }

    /// <summary>In a gamespace launched from TopoMojo the manager is the launching player.</summary>
    [Fact]
    public async Task The_gamespaces_manager_is_refused_a_hidden_vm()
    {
        var scene = await SeedScene();
        var manager = await Actor().PlayerOn(scene.Gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(manager).GetAsync($"api/vm/{scene.Hidden.Id}", Ct));
    }

    [Fact]
    public async Task The_gamespace_row_manager_is_refused_a_hidden_vm()
    {
        var workspace = TestData.Workspace();
        var grader = TestData.Template(workspace.Id, name: "grader");
        grader.IsHidden = true;
        var manager = await Actor().SeedAsync(Ct);
        var gamespace = TestData.Gamespace(workspace, managerId: manager.Id);
        await Seed(workspace, grader, gamespace);
        var vm = Hypervisor.AddVm("grader", gamespace.Id);

        await AssertForbidden(() => Client(manager).GetAsync($"api/vm/{vm.Id}", Ct));
    }

    /// <summary>
    /// A gamespace whose workspace was deleted has no templates to say which VMs are visible, so its VMs are
    /// treated as hidden, as its VM list already treats them.
    /// </summary>
    private async Task<(Data.Gamespace Gamespace, HypervisorVm Vm, TestActor Player)> SeedOrphanedGamespace()
    {
        var workspace = TestData.Workspace();
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        gamespace.WorkspaceId = null;
        await Seed(gamespace);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        return (gamespace, Hypervisor.AddVm("web", gamespace.Id), player);
    }

    [Fact]
    public async Task A_player_is_refused_a_vm_of_a_gamespace_whose_workspace_was_deleted()
    {
        var (_, vm, player) = await SeedOrphanedGamespace();

        await AssertForbidden(() => Client(player).GetAsync($"api/vm/{vm.Id}", Ct));
    }

    [Fact]
    public async Task An_administrator_stops_a_vm_of_a_gamespace_whose_workspace_was_deleted()
    {
        var (gamespace, vm, _) = await SeedOrphanedGamespace();
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var response = await Send(Client(administrator), "stop", vm);

        await AssertReached("stop", response, vm, gamespace.Id);
    }

    [Fact]
    public async Task An_observer_is_refused_a_vm_of_a_gamespace_whose_workspace_was_deleted_and_still_lists_vms()
    {
        var (_, vm, _) = await SeedOrphanedGamespace();
        var observer = await Actor().WithRole(UserRole.Observer).WithScope(Audience).SeedAsync(Ct);

        await AssertForbidden(() => Client(observer).GetAsync($"api/vm/{vm.Id}", Ct));

        var listed = await Read<HypervisorVm[]>(await Client(observer).GetAsync("api/vms", Ct));
        Assert.DoesNotContain(listed, v => v.Id == vm.Id);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task An_administrator_reaches_a_hidden_vm(string route)
    {
        var scene = await SeedScene();
        PrepareConsole(scene.Hidden);
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var response = await Send(Client(administrator), route, scene.Hidden);

        await AssertReached(route, response, scene.Hidden, scene.Gamespace.Id);
    }

    [Theory]
    [InlineData("load")]
    [InlineData("stop")]
    [InlineData("change")]
    [InlineData("console")]
    public async Task An_observer_whose_scope_holds_the_audience_reaches_a_hidden_vm(string route)
    {
        var scene = await SeedScene();
        PrepareConsole(scene.Hidden);
        var observer = await Actor().WithRole(UserRole.Observer).WithScope(Audience).SeedAsync(Ct);

        var response = await Send(Client(observer), route, scene.Hidden);

        await AssertReached(route, response, scene.Hidden, scene.Gamespace.Id);
    }

    /// <summary>Observers can't delete a visible VM, and a hidden one is no different.</summary>
    [Theory]
    [InlineData("delete")]
    [InlineData("delete-op")]
    public async Task An_observer_whose_scope_holds_the_audience_is_refused_a_hidden_vms_delete(string route)
    {
        var scene = await SeedScene();
        var observer = await Actor().WithRole(UserRole.Observer).WithScope(Audience).SeedAsync(Ct);

        await AssertForbidden(() => Send(Client(observer), route, scene.Hidden));
    }

    [Fact]
    public async Task An_observer_without_the_audience_is_refused_a_hidden_vm()
    {
        var scene = await SeedScene();
        var observer = await Actor().WithRole(UserRole.Observer).WithScope("another-audience").PlayerOn(scene.Gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(observer).GetAsync($"api/vm/{scene.Hidden.Id}", Ct));
    }

    /// <summary>Workspace VMs are unchanged: editors build hidden templates' VMs.</summary>
    [Fact]
    public async Task A_workspace_editor_reaches_the_workspace_vm_of_a_hidden_template()
    {
        var workspace = TestData.Workspace();
        var grader = TestData.Template(workspace.Id, name: "grader");
        grader.IsHidden = true;
        await Seed(workspace, grader);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);
        var vm = Hypervisor.AddVm("grader", workspace.Id);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).GetAsync($"api/vm/{vm.Id}", Ct));
    }

    [Fact]
    public async Task A_replica_of_a_hidden_template_is_hidden()
    {
        var scene = await SeedScene(hiddenVm: "grader_2");

        await AssertForbidden(() => Client(scene.Player).GetAsync($"api/vm/{scene.Hidden.Id}", Ct));
    }

    /// <summary>A variant template <c>grader_v1</c> deploys as <c>grader</c> in the gamespace of variant 0.</summary>
    [Fact]
    public async Task A_variant_of_a_hidden_template_is_hidden()
    {
        var scene = await SeedScene(hiddenTemplate: "grader_v1", hiddenVm: "grader", variant: 1);

        await AssertForbidden(() => Client(scene.Player).GetAsync($"api/vm/{scene.Hidden.Id}", Ct));
    }

    [Fact]
    public async Task A_gamespace_vm_that_matches_no_template_is_hidden()
    {
        var scene = await SeedScene();
        var stray = Hypervisor.AddVm("stray", scene.Gamespace.Id);

        await AssertForbidden(() => Client(scene.Player).GetAsync($"api/vm/{stray.Id}", Ct));
    }

    /// <summary>
    /// Events reach a connection in the order they are sent, so once the visible VM's event arrives, an
    /// event for the hidden VM sent before it would have arrived too.
    /// </summary>
    [Fact]
    public async Task A_hidden_vms_event_does_not_reach_a_player_on_the_gamespace_channel()
    {
        var scene = await SeedScene();
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var received = new ConcurrentQueue<string>();
        var visibleSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hub = HubConnectionFor(
            "hub", (TestAuthHandler.UserHeader, scene.Player.Id), (TestAuthHandler.NameHeader, scene.Player.Name));
        hub.On<JsonElement>("VmEvent", e =>
        {
            string id = e.GetProperty("model").GetProperty("id").GetString();
            received.Enqueue(id);
            if (id == scene.Visible.Id)
                visibleSeen.TrySetResult();
        });
        await hub.StartAsync(Ct);
        await hub.InvokeAsync("Listen", scene.Gamespace.Id, Ct);

        await AssertStatus(HttpStatusCode.OK, await Send(Client(administrator), "stop", scene.Hidden));
        await AssertStatus(HttpStatusCode.OK, await Send(Client(administrator), "stop", scene.Visible));
        await visibleSeen.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal([scene.Visible.Id], received);
    }
}
