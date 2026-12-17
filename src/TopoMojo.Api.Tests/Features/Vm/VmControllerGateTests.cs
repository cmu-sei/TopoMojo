// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Vm;

/// <summary>
/// Who may reach each <c>VmController</c> action. A VM belongs to the gamespace or workspace its name's tag
/// (<c>name#tag</c>) names; <c>CanManageVm</c> admits the tag's players, its gamespace manager, its
/// workspace's workers, a caller whose id is the tag, and an Observer whose scope holds the tag's workspace
/// audience. <c>CanDeleteVm</c> has no observer path.
/// </summary>
public class VmControllerGateTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    /// <summary>The audience of the workspaces an observer's scope reaches in these tests.</summary>
    private const string Audience = "vm-observers";

    private async Task<(Data.Gamespace Gamespace, TopoMojo.Hypervisor.Vm Vm)> SeedGamespaceVm(string audience = null)
    {
        var workspace = TestData.Workspace(audience: audience);
        var template = TestData.Template(workspace.Id, name: $"vm{TestData.Short()}");
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(workspace, template, gamespace);

        return (gamespace, Hypervisor.AddVm(template.Name, gamespace.Id));
    }

    private async Task<TestActor> PlayerOnAnotherGamespace()
    {
        var (other, _) = await SeedGamespaceVm();

        return await Actor().PlayerOn(other.Id).SeedAsync(Ct);
    }

    private Task<TestActor> AudienceObserver() =>
        Actor().WithRole(UserRole.Observer).WithScope(Audience).SeedAsync(Ct);

    private static VmOperation Operation(TopoMojo.Hypervisor.Vm vm, VmOperationType type) => new() { Id = vm.Id, Type = type };

    private async Task<(Data.Template Template, TopoMojo.Hypervisor.Vm Deployed)> SeedWorkspaceTemplate(string audience = null)
    {
        var workspace = TestData.Workspace(audience: audience);
        var template = TestData.Template(workspace.Id);
        await Seed(workspace, template);

        return (template, new TopoMojo.Hypervisor.Vm { Id = template.Id, Name = $"{template.Name}#{workspace.Id}" });
    }

    private async Task<TestActor> WorkerOnAnotherWorkspace()
    {
        var other = TestData.Workspace();
        await Seed(other);

        return await Actor().WorkerOn(other.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
    }

    // V1 GET api/vms

    [Fact]
    public async Task List_is_allowed_for_an_observer()
    {
        var observer = await Actor().WithRole(UserRole.Observer).SeedAsync(Ct);
        string filter = TestData.NewId();

        var response = await Client(observer).GetAsync($"api/vms?filter={filter}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task List_is_forbidden_for_a_builder()
    {
        var builder = await Actor().WithRole(UserRole.Builder).SeedAsync(Ct);
        string filter = TestData.NewId();

        await AssertForbidden(() => Client(builder).GetAsync($"api/vms?filter={filter}", Ct), filter);
    }

    // V2 GET api/vm/{id}

    [Fact]
    public async Task Load_is_allowed_for_a_player_in_the_vms_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var loaded = await Read<TopoMojo.Hypervisor.Vm>(await Client(player).GetAsync($"api/vm/{vm.Id}", Ct));

        Assert.Equal((vm.Id, vm.Name), (loaded.Id, loaded.Name));
    }

    [Fact]
    public async Task Load_is_forbidden_for_a_player_in_another_gamespace()
    {
        var (_, vm) = await SeedGamespaceVm();
        var player = await PlayerOnAnotherGamespace();

        await AssertVmForbidden(() => Client(player).GetAsync($"api/vm/{vm.Id}", Ct), vm);
    }

    [Fact]
    public async Task Load_is_allowed_for_the_gamespace_manager()
    {
        var workspace = TestData.Workspace();
        var manager = await Actor().SeedAsync(Ct);
        var template = TestData.Template(workspace.Id, name: $"vm{TestData.Short()}");
        var gamespace = TestData.Gamespace(workspace, managerId: manager.Id);
        await Seed(workspace, template, gamespace);
        var vm = Hypervisor.AddVm(template.Name, gamespace.Id);

        var response = await Client(manager).GetAsync($"api/vm/{vm.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Load_is_allowed_for_a_worker_without_edit_on_the_vms_workspace()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var vm = Hypervisor.AddVm($"vm{TestData.Short()}", workspace.Id);
        var worker = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        var response = await Client(worker).GetAsync($"api/vm/{vm.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Load_is_forbidden_for_a_worker_on_another_workspace()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var vm = Hypervisor.AddVm($"vm{TestData.Short()}", workspace.Id);
        var worker = await WorkerOnAnotherWorkspace();

        await AssertVmForbidden(() => Client(worker).GetAsync($"api/vm/{vm.Id}", Ct), vm);
    }

    [Fact]
    public async Task Load_is_allowed_for_an_observer_whose_scope_holds_the_workspace_audience()
    {
        var (_, vm) = await SeedGamespaceVm(audience: Audience);
        var observer = await AudienceObserver();

        var response = await Client(observer).GetAsync($"api/vm/{vm.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Load_is_forbidden_for_an_observer_whose_scope_lacks_the_workspace_audience()
    {
        var (_, vm) = await SeedGamespaceVm(audience: "another-audience");
        var observer = await AudienceObserver();

        await AssertVmForbidden(() => Client(observer).GetAsync($"api/vm/{vm.Id}", Ct), vm);
    }

    [Fact]
    public async Task Load_is_forbidden_for_a_user_holding_the_audience_scope_who_is_not_an_observer()
    {
        var (_, vm) = await SeedGamespaceVm(audience: Audience);
        var builder = await Actor().WithRole(UserRole.Builder).WithScope(Audience).SeedAsync(Ct);

        await AssertVmForbidden(() => Client(builder).GetAsync($"api/vm/{vm.Id}", Ct), vm);
    }

    [Fact]
    public async Task Load_is_allowed_when_the_vms_tag_is_the_callers_own_id()
    {
        var caller = await Actor().SeedAsync(Ct);
        var vm = Hypervisor.AddVm($"vm{TestData.Short()}", caller.Id);

        var response = await Client(caller).GetAsync($"api/vm/{vm.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    // V3 PUT api/vm

    [Fact]
    public async Task Change_is_allowed_for_a_player_in_the_vms_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).PutAsync("api/vm", Body(Operation(vm, VmOperationType.Stop)), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Change_is_forbidden_for_a_player_in_another_gamespace()
    {
        var (_, vm) = await SeedGamespaceVm();
        var player = await PlayerOnAnotherGamespace();

        await AssertVmForbidden(() => Client(player).PutAsync("api/vm", Body(Operation(vm, VmOperationType.Stop)), Ct), vm);
    }

    /// <summary>A delete sent as a state change is gated as a delete, which has no observer path.</summary>
    [Fact]
    public async Task Change_to_delete_is_forbidden_for_an_observer_whose_scope_holds_the_workspace_audience()
    {
        var (_, vm) = await SeedGamespaceVm(audience: Audience);
        var observer = await AudienceObserver();

        await AssertVmForbidden(() => Client(observer).PutAsync("api/vm", Body(Operation(vm, VmOperationType.Delete)), Ct), vm);
    }

    [Fact]
    public async Task Change_to_stop_is_allowed_for_an_observer_whose_scope_holds_the_workspace_audience()
    {
        var (_, vm) = await SeedGamespaceVm(audience: Audience);
        var observer = await AudienceObserver();

        var response = await Client(observer).PutAsync("api/vm", Body(Operation(vm, VmOperationType.Stop)), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Change_to_delete_is_allowed_for_a_player_in_the_vms_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).PutAsync("api/vm", Body(Operation(vm, VmOperationType.Delete)), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Change_to_delete_is_forbidden_for_a_player_in_another_gamespace()
    {
        var (_, vm) = await SeedGamespaceVm();
        var player = await PlayerOnAnotherGamespace();

        await AssertVmForbidden(() => Client(player).PutAsync("api/vm", Body(Operation(vm, VmOperationType.Delete)), Ct), vm);
    }

    // V4 DELETE api/vm/{id}

    [Fact]
    public async Task Delete_is_allowed_for_a_player_in_the_vms_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).DeleteAsync($"api/vm/{vm.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Delete_is_forbidden_for_an_observer_whose_scope_holds_the_workspace_audience()
    {
        var (_, vm) = await SeedGamespaceVm(audience: Audience);
        var observer = await AudienceObserver();

        await AssertVmForbidden(() => Client(observer).DeleteAsync($"api/vm/{vm.Id}", Ct), vm);
    }

    [Fact]
    public async Task Delete_is_forbidden_for_a_player_in_another_gamespace()
    {
        var (_, vm) = await SeedGamespaceVm();
        var player = await PlayerOnAnotherGamespace();

        await AssertVmForbidden(() => Client(player).DeleteAsync($"api/vm/{vm.Id}", Ct), vm);
    }

    // V5 PUT api/vm/{id}/change

    [Fact]
    public async Task Reconfigure_is_allowed_for_a_player_setting_a_net_of_its_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        var change = new VmKeyValue { Key = "net", Value = $"lan#{gamespace.Id}" };

        var response = await Client(player).PutAsync($"api/vm/{vm.Id}/change", Body(change), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Reconfigure_is_forbidden_for_a_player_in_another_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await PlayerOnAnotherGamespace();
        var change = new VmKeyValue { Key = "net", Value = $"lan#{gamespace.Id}" };

        await AssertVmForbidden(() => Client(player).PutAsync($"api/vm/{vm.Id}/change", Body(change), Ct), vm);
    }

    /// <summary>A net with no tag is a shared network: only a Builder may attach a VM to one.</summary>
    [Fact]
    public async Task Reconfigure_refuses_a_player_a_net_without_a_tag()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        var change = new VmKeyValue { Key = "net", Value = "bridge-net" };

        await AssertRefused(HttpStatusCode.BadRequest, "ActionForbidden",
            () => Client(player).PutAsync($"api/vm/{vm.Id}/change", Body(change), Ct));

        Assert.Empty(VmCallsBeyondLookup(vm));
    }

    [Fact]
    public async Task Reconfigure_lets_a_builder_player_set_a_net_without_a_tag()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var builder = await Actor().WithRole(UserRole.Builder).PlayerOn(gamespace.Id).SeedAsync(Ct);
        var change = new VmKeyValue { Key = "net", Value = "bridge-net" };

        var response = await Client(builder).PutAsync($"api/vm/{vm.Id}/change", Body(change), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    // V6 PUT api/vm/{id}/answer

    [Fact]
    public async Task Answer_is_allowed_for_a_player_in_the_vms_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).PutAsync($"api/vm/{vm.Id}/answer", Body(new VmAnswer { QuestionId = "q1", ChoiceKey = "0" }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Answer_is_forbidden_for_a_player_in_another_gamespace()
    {
        var (_, vm) = await SeedGamespaceVm();
        var player = await PlayerOnAnotherGamespace();

        await AssertVmForbidden(
            () => Client(player).PutAsync($"api/vm/{vm.Id}/answer", Body(new VmAnswer { QuestionId = "q1", ChoiceKey = "0" }), Ct), vm);
    }

    // V7 GET api/vm/{id}/isos

    [Fact]
    public async Task Isos_are_allowed_for_a_player_in_the_vms_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).GetAsync($"api/vm/{vm.Id}/isos", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Isos_are_forbidden_for_a_player_in_another_gamespace()
    {
        var (_, vm) = await SeedGamespaceVm();
        var player = await PlayerOnAnotherGamespace();

        await AssertVmForbidden(() => Client(player).GetAsync($"api/vm/{vm.Id}/isos", Ct), vm);
    }

    // V8 GET api/vm/{id}/nets

    [Fact]
    public async Task Nets_are_allowed_for_a_player_in_the_vms_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).GetAsync($"api/vm/{vm.Id}/nets", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Nets_are_forbidden_for_a_player_in_another_gamespace()
    {
        var (_, vm) = await SeedGamespaceVm();
        var player = await PlayerOnAnotherGamespace();

        await AssertVmForbidden(() => Client(player).GetAsync($"api/vm/{vm.Id}/nets", Ct), vm);
    }

    // V9 GET api/vm-console/{id}

    [Fact]
    public async Task Console_is_allowed_for_a_player_in_the_vms_gamespace()
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Client(player).GetAsync($"api/vm-console/{vm.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Console_is_forbidden_for_a_player_in_another_gamespace()
    {
        var (_, vm) = await SeedGamespaceVm();
        var player = await PlayerOnAnotherGamespace();

        await AssertVmForbidden(() => Client(player).GetAsync($"api/vm-console/{vm.Id}", Ct), vm);
    }

    // V10 GET api/vm-template/{id}

    [Fact]
    public async Task Resolve_from_template_is_allowed_for_a_worker_without_edit_on_its_workspace()
    {
        var (template, _) = await SeedWorkspaceTemplate();
        var worker = await Actor().WorkerOn(template.WorkspaceId, TopoMojo.Permission.None).SeedAsync(Ct);

        var response = await Client(worker).GetAsync($"api/vm-template/{template.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Resolve_from_template_is_forbidden_for_a_manager_of_another_workspace()
    {
        var (template, deployed) = await SeedWorkspaceTemplate();
        var worker = await WorkerOnAnotherWorkspace();

        await AssertVmForbidden(() => Client(worker).GetAsync($"api/vm-template/{template.Id}", Ct), deployed);
    }

    // V11 POST api/vm-template/{id}

    [Fact]
    public async Task Deploy_from_template_is_allowed_for_a_worker_without_edit_on_its_workspace()
    {
        var (template, _) = await SeedWorkspaceTemplate();
        var worker = await Actor().WorkerOn(template.WorkspaceId, TopoMojo.Permission.None).SeedAsync(Ct);

        var response = await Client(worker).PostAsync($"api/vm-template/{template.Id}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Deploy_from_template_is_forbidden_for_a_manager_of_another_workspace()
    {
        var (template, deployed) = await SeedWorkspaceTemplate();
        var worker = await WorkerOnAnotherWorkspace();

        await AssertVmForbidden(() => Client(worker).PostAsync($"api/vm-template/{template.Id}", null, Ct), deployed);
    }

    /// <summary>An Observer whose scope holds a workspace's audience deploys that workspace's template VMs.</summary>
    [Fact]
    public async Task Deploy_from_template_is_allowed_for_an_observer_whose_scope_holds_the_workspace_audience()
    {
        var (template, _) = await SeedWorkspaceTemplate(audience: Audience);
        var observer = await AudienceObserver();

        var response = await Client(observer).PostAsync($"api/vm-template/{template.Id}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    // V12 PUT api/vm-template/{id}

    [Fact]
    public async Task Initialize_template_is_allowed_for_a_worker_without_edit_on_its_workspace()
    {
        var (template, _) = await SeedWorkspaceTemplate();
        var worker = await Actor().WorkerOn(template.WorkspaceId, TopoMojo.Permission.None).SeedAsync(Ct);

        var response = await Client(worker).PutAsync($"api/vm-template/{template.Id}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Initialize_template_is_forbidden_for_a_manager_of_another_workspace()
    {
        var (template, deployed) = await SeedWorkspaceTemplate();
        var worker = await WorkerOnAnotherWorkspace();

        await AssertVmForbidden(() => Client(worker).PutAsync($"api/vm-template/{template.Id}", null, Ct), deployed);
    }

    // V13 POST api/pod/{host}

    [Fact]
    public async Task Reload_host_is_allowed_for_an_administrator()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string host = $"esx-{TestData.NewId()}";

        var response = await Client(admin).PostAsync($"api/pod/{host}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Reload_host_is_forbidden_for_a_creator()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);
        string host = $"esx-{TestData.NewId()}";

        await AssertForbidden(() => Client(creator).PostAsync($"api/pod/{host}", null, Ct), host);
    }
}
