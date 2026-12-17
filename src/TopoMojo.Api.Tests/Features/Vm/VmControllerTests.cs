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
using HypervisorVm = TopoMojo.Hypervisor.Vm;

namespace TopoMojo.Api.Tests.Features.Vm;

/// <summary>
/// What each <c>VmController</c> action does for a caller the gate admits: what it asks the hypervisor,
/// what it answers, and how it refuses.
/// </summary>
public class VmControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    /// <summary>The audience of the workspaces an observer's scope reaches in these tests.</summary>
    private const string Audience = "vm-list-observers";

    private async Task<(Data.Gamespace Gamespace, HypervisorVm Vm)> SeedGamespaceVm(string audience = null, string vmName = null)
    {
        var workspace = TestData.Workspace(audience: audience);
        var template = TestData.Template(workspace.Id, name: vmName ?? $"vm{TestData.Short()}");
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(workspace, template, gamespace);

        return (gamespace, Hypervisor.AddVm(template.Name, gamespace.Id));
    }

    private async Task<(Data.Gamespace Gamespace, HypervisorVm Vm, TestActor Player)> SeedPlayedVm(UserRole role = UserRole.User)
    {
        var (gamespace, vm) = await SeedGamespaceVm();
        var player = await Actor().WithRole(role).PlayerOn(gamespace.Id).SeedAsync(Ct);

        return (gamespace, vm, player);
    }

    private async Task<(Data.Workspace Workspace, Data.Template Template)> SeedTemplate(bool hostAffinity = false)
    {
        var workspace = TestData.Workspace();
        workspace.HostAffinity = hostAffinity;
        var template = TestData.Template(workspace.Id);
        await Seed(workspace, template);

        return (workspace, template);
    }

    private HypervisorCall SingleCall(string method, string key) => Assert.Single(Hypervisor.CallsTo(method, key));

    // List

    [Fact]
    public async Task List_for_an_observer_holds_only_the_vms_of_its_audience_and_of_gamespaces_it_plays()
    {
        string token = TestData.Short();
        var (_, inAudience) = await SeedGamespaceVm(Audience, $"{token}a");
        var (_, _) = await SeedGamespaceVm("another-audience", $"{token}b");
        var (played, playedVm) = await SeedGamespaceVm("another-audience", $"{token}c");
        var observer = await Actor().WithRole(UserRole.Observer).WithScope(Audience).PlayerOn(played.Id).SeedAsync(Ct);

        var vms = await Read<HypervisorVm[]>(await Client(observer).GetAsync($"api/vms?filter={token}", Ct));

        Assert.Equivalent(new[] { inAudience.Name, playedVm.Name }, vms.Select(v => v.Name), strict: true);
    }

    [Fact]
    public async Task List_names_each_vms_group_after_its_gamespace_its_workspace_or_none()
    {
        string token = TestData.Short();
        var (gamespace, gamespaceVm) = await SeedGamespaceVm(vmName: $"{token}g");
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var workspaceVm = Hypervisor.AddVm($"{token}w", workspace.Id);
        string orphanTag = TestData.NewId();
        var orphan = Hypervisor.AddVm($"{token}o", orphanTag);
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var vms = await Read<HypervisorVm[]>(await Client(admin).GetAsync($"api/vms?filter={token}", Ct));

        Assert.Equivalent(
            new[]
            {
                (gamespaceVm.Name, $"gamespace: {gamespace.Name}#{gamespace.Id}"),
                (workspaceVm.Name, $"workspace: {workspace.Name}#{workspace.Id}"),
                (orphan.Name, $"__orphaned#{orphanTag}"),
            },
            vms.Select(v => (v.Name, v.GroupName)),
            strict: true);
    }

    // Change

    [Fact]
    public async Task Change_to_stop_stops_the_vm_and_returns_it()
    {
        var (gamespace, vm, player) = await SeedPlayedVm();

        var stopped = await Read<HypervisorVm>(await Client(player).PutAsync(
            "api/vm", Body(new VmOperation { Id = vm.Id, Type = VmOperationType.Stop }), Ct));

        Assert.Equal((vm.Id, VmPowerState.Off), (stopped.Id, stopped.State));
        Assert.Equal(VmPowerState.Off, Assert.Single(Hypervisor.VmsTagged(gamespace.Id)).State);
    }

    [Fact]
    public async Task Change_to_delete_removes_the_vm()
    {
        var (gamespace, vm, player) = await SeedPlayedVm();

        var response = await Client(player).PutAsync("api/vm", Body(new VmOperation { Id = vm.Id, Type = VmOperationType.Delete }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Empty(Hypervisor.VmsTagged(gamespace.Id));
    }

    /// <summary>A workspace VM is not saved over its disks while a gamespace deployed from them is running.</summary>
    [Fact]
    public async Task Change_to_save_is_refused_while_the_workspace_has_an_active_gamespace()
    {
        var workspace = TestData.Workspace();
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(workspace, gamespace);
        var vm = Hypervisor.AddVm($"vm{TestData.Short()}", workspace.Id);
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).PutAsync("api/vm", Body(new VmOperation { Id = vm.Id, Type = VmOperationType.Save }), Ct);

        await AssertValidationProblem("op", "WorkspaceNotIsolated", response);
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.ChangeState), vm.Id));
    }

    [Fact]
    public async Task Change_to_save_asks_the_hypervisor_when_the_workspace_has_no_active_gamespace()
    {
        var workspace = TestData.Workspace();
        var ended = TestData.Gamespace(workspace, managerId: TestData.NewId(), ended: true);
        await Seed(workspace, ended);
        var vm = Hypervisor.AddVm($"vm{TestData.Short()}", workspace.Id);
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).PutAsync("api/vm", Body(new VmOperation { Id = vm.Id, Type = VmOperationType.Save }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(VmOperationType.Save, Assert.IsType<VmOperation>(SingleCall(nameof(IHypervisorService.ChangeState), vm.Id).Args[0]).Type);
    }

    // Delete

    [Fact]
    public async Task Delete_removes_the_vm_and_returns_it()
    {
        var (gamespace, vm, player) = await SeedPlayedVm();

        var deleted = await Read<HypervisorVm>(await Client(player).DeleteAsync($"api/vm/{vm.Id}", Ct));

        Assert.Equal((vm.Id, "deleted"), (deleted.Id, deleted.Status));
        Assert.Empty(Hypervisor.VmsTagged(gamespace.Id));
    }

    // Reconfigure

    [Fact]
    public async Task Reconfigure_passes_the_change_to_the_hypervisor_unprivileged()
    {
        var (gamespace, vm, player) = await SeedPlayedVm();
        string net = $"lan#{gamespace.Id}";

        await AssertStatus(HttpStatusCode.OK, await Client(player).PutAsync($"api/vm/{vm.Id}/change", Body(new VmKeyValue { Key = "net", Value = net }), Ct));

        var call = SingleCall(nameof(IHypervisorService.ChangeConfiguration), vm.Id);
        Assert.Equal(("net", net, false), (((VmKeyValue)call.Args[1]).Key, ((VmKeyValue)call.Args[1]).Value, (bool)call.Args[2]));
    }

    /// <summary>A Builder's change is unprivileged too while AllowPrivilegedNetworkIsolationExemption is off.</summary>
    [Fact]
    public async Task Reconfigure_by_a_builder_is_unprivileged_by_default()
    {
        var (_, vm, builder) = await SeedPlayedVm(UserRole.Builder);

        await AssertStatus(HttpStatusCode.OK, await Client(builder).PutAsync($"api/vm/{vm.Id}/change", Body(new VmKeyValue { Key = "net", Value = "bridge-net" }), Ct));

        Assert.False((bool)SingleCall(nameof(IHypervisorService.ChangeConfiguration), vm.Id).Args[2]);
    }

    [Fact]
    public async Task Reconfigure_refuses_a_players_iso_path_in_another_workspaces_folder()
    {
        var (_, vm, player) = await SeedPlayedVm();
        var other = TestData.Workspace();
        await Seed(other);
        string iso = $"{other.Id}/answers.iso";

        await AssertRefused(
            HttpStatusCode.BadRequest,
            "ActionForbidden",
            () => Client(player).PutAsync($"api/vm/{vm.Id}/change", Body(new VmKeyValue { Key = "iso", Value = iso }), Ct));
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.ChangeConfiguration), vm.Id));
    }

    // Answer

    [Fact]
    public async Task Answer_passes_the_answer_to_the_hypervisor()
    {
        var (_, vm, player) = await SeedPlayedVm();

        await AssertStatus(HttpStatusCode.OK, await Client(player).PutAsync($"api/vm/{vm.Id}/answer", Body(new VmAnswer { QuestionId = "q7", ChoiceKey = "2" }), Ct));

        var answer = (VmAnswer)SingleCall(nameof(IHypervisorService.Answer), vm.Id).Args[1];
        Assert.Equal(("q7", "2"), (answer.QuestionId, answer.ChoiceKey));
    }

    // Isos and nets

    [Fact]
    public async Task Isos_are_the_hypervisors_isos_for_the_vms_tag()
    {
        var (gamespace, vm, player) = await SeedPlayedVm();
        Hypervisor.SetIsos(gamespace.Id, $"{gamespace.Id}/tools.iso", "00000000-0000-0000-0000-000000000000/public.iso");

        var options = await Read<VmOptions>(await Client(player).GetAsync($"api/vm/{vm.Id}/isos", Ct));

        Assert.Equal([$"{gamespace.Id}/tools.iso", "00000000-0000-0000-0000-000000000000/public.iso"], options.Iso);
    }

    [Fact]
    public async Task Nets_for_a_player_leave_out_the_nets_without_a_tag()
    {
        var (gamespace, vm, player) = await SeedPlayedVm();
        Hypervisor.SetNets(gamespace.Id, $"lan#{gamespace.Id}", "bridge-net");

        var options = await Read<VmOptions>(await Client(player).GetAsync($"api/vm/{vm.Id}/nets", Ct));

        Assert.Equal([$"lan#{gamespace.Id}"], options.Net);
    }

    [Fact]
    public async Task Nets_for_a_builder_include_the_nets_without_a_tag()
    {
        var (gamespace, vm, builder) = await SeedPlayedVm(UserRole.Builder);
        Hypervisor.SetNets(gamespace.Id, $"lan#{gamespace.Id}", "bridge-net");

        var options = await Read<VmOptions>(await Client(builder).GetAsync($"api/vm/{vm.Id}/nets", Ct));

        Assert.Equal([$"lan#{gamespace.Id}", "bridge-net"], options.Net);
    }

    // Console

    [Fact]
    public async Task Console_without_a_url_is_returned_as_the_hypervisor_gave_it()
    {
        var (_, vm, player) = await SeedPlayedVm();

        var console = await Read<VmConsole>(await Client(player).GetAsync($"api/vm-console/{vm.Id}", Ct));

        Assert.Equal((vm.Id, "", null), (console.Id, console.Url, console.Error));
        Assert.Equal(vm.Name, $"{console.Name}#{console.IsolationId}");
    }

    [Fact]
    public async Task Console_of_a_vm_the_hypervisor_does_not_hold_answers_the_retry_error()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var console = await Read<VmConsole>(await Client(admin).GetAsync($"api/vm-console/{TestData.NewId()}", Ct));

        Assert.Equal(("The console is temporarily unavailable. Retrying.", VmActivityKind.Unknown), (console.Error, console.Activity?.Kind));
    }

    [Fact]
    public async Task Load_of_a_vm_the_hypervisor_does_not_hold_answers_no_content()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.NoContent, await Client(admin).GetAsync($"api/vm/{TestData.NewId()}", Ct));
    }

    /// <summary>The default handler, querystring, with no Core:ConsoleHost: the url keeps its host and names it in vmhost.</summary>
    [Fact]
    public async Task Console_url_names_the_vm_host_in_the_query_when_no_console_host_is_set()
    {
        var (_, vm, player) = await SeedPlayedVm();
        Hypervisor.SetConsole(vm.Id, TestData.VmConsole(vm, "wss://esx1.example.test/ticket/abc"));

        var console = await Read<VmConsole>(await Client(player).GetAsync($"api/vm-console/{vm.Id}", Ct));

        Assert.Equal("wss://esx1.example.test/ticket/abc?vmhost=esx1.example.test", console.Url);
    }

    // Templates

    [Fact]
    public async Task Resolve_from_template_reports_a_vm_not_yet_deployed_as_initialized()
    {
        var (workspace, template) = await SeedTemplate();
        var worker = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var vm = await Read<HypervisorVm>(await Client(worker).GetAsync($"api/vm-template/{template.Id}", Ct));

        Assert.Equal(($"{template.Name}#{workspace.Id}", "initialized"), (vm.Name, vm.Status));
    }

    [Fact]
    public async Task Resolve_from_template_reports_a_deployed_vm_as_deployed()
    {
        var (workspace, template) = await SeedTemplate();
        var deployed = Hypervisor.AddVm(template.Name, workspace.Id);
        var worker = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var vm = await Read<HypervisorVm>(await Client(worker).GetAsync($"api/vm-template/{template.Id}", Ct));

        Assert.Equal((deployed.Id, "deployed"), (vm.Id, vm.Status));
    }

    [Fact]
    public async Task Deploy_from_template_deploys_it_under_the_workspace_tag_unprivileged()
    {
        var (workspace, template) = await SeedTemplate();
        var worker = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var vm = await Read<HypervisorVm>(await Client(worker).PostAsync($"api/vm-template/{template.Id}", null, Ct));

        var call = SingleCall(nameof(IHypervisorService.Deploy), workspace.Id);
        Assert.Equal(
            (template.Id, template.Name, workspace.Id, false),
            (((VmTemplate)call.Args[0]).Id, ((VmTemplate)call.Args[0]).Name, ((VmTemplate)call.Args[0]).IsolationTag, (bool)call.Args[1]));
        Assert.Equal(vm.Id, Assert.Single(Hypervisor.VmsTagged(workspace.Id)).Id);
    }

    [Fact]
    public async Task Deploy_from_template_by_a_builder_is_privileged()
    {
        var (workspace, template) = await SeedTemplate();
        var builder = await Actor().WithRole(UserRole.Builder).WorkerOn(workspace.Id).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(builder).PostAsync($"api/vm-template/{template.Id}", null, Ct));

        Assert.True((bool)SingleCall(nameof(IHypervisorService.Deploy), workspace.Id).Args[1]);
    }

    /// <summary>With host affinity the VM is deployed stopped, then placed and started with its siblings.</summary>
    [Fact]
    public async Task Deploy_from_template_with_host_affinity_sets_the_affinity_and_reports_the_vm_running()
    {
        var (workspace, template) = await SeedTemplate(hostAffinity: true);
        var worker = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var vm = await Read<HypervisorVm>(await Client(worker).PostAsync($"api/vm-template/{template.Id}", null, Ct));

        var call = SingleCall(nameof(IHypervisorService.SetAffinity), workspace.Id);
        Assert.Equal((workspace.Id, true), ((string)call.Args[0], (bool)call.Args[2]));
        Assert.Equal(VmPowerState.Running, vm.State);
        Assert.False(((VmTemplate)SingleCall(nameof(IHypervisorService.Deploy), workspace.Id).Args[0]).AutoStart);
    }

    [Fact]
    public async Task Initialize_template_creates_its_disks_and_returns_the_progress()
    {
        var (workspace, template) = await SeedTemplate();
        var worker = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        int progress = await Read<int>(await Client(worker).PutAsync($"api/vm-template/{template.Id}", null, Ct));

        Assert.Equal(100, progress);
        Assert.Equal(template.Id, ((VmTemplate)SingleCall(nameof(IHypervisorService.CreateDisks), workspace.Id).Args[0]).Id);
    }

    /// <summary>A template id that names no template is answered with a 500.</summary>
    [Fact]
    public async Task Deploy_from_an_unknown_template_answers_with_a_server_error()
    {
        var builder = await Actor().WithRole(UserRole.Builder).SeedAsync(Ct);
        string id = TestData.NewId();

        var response = await Client(builder).PostAsync($"api/vm-template/{id}", null, Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Empty(Hypervisor.CallsMentioning(id));
    }

    /// <summary>A template in no workspace is tagged with the empty guid, which no member's grant reaches.</summary>
    [Fact]
    public async Task Deploy_from_a_template_in_no_workspace_is_forbidden_for_a_creator()
    {
        var template = TestData.Template(workspaceId: null);
        await Seed(template);
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).PostAsync($"api/vm-template/{template.Id}", null, Ct), template.Id);
    }

    // A caller-chosen name#tag

    /// <summary>
    /// The gates read the tag from the id the caller sends when it holds a '#'. Another gamespace's VM id
    /// with the caller's own tag appended matches none of the caller's gamespace templates, so it is
    /// refused like a hidden VM and nothing of that VM is returned.
    /// </summary>
    [Fact]
    public async Task Load_of_another_gamespaces_vm_id_tagged_with_the_callers_gamespace_is_forbidden()
    {
        var (own, _, player) = await SeedPlayedVm();
        var (_, victim) = await SeedGamespaceVm();

        var response = await Client(player).GetAsync($"api/vm/{victim.Id}%23{own.Id}", Ct);

        await AssertStatus(HttpStatusCode.Forbidden, response);
    }

    [Fact]
    public async Task Change_of_another_gamespaces_vm_name_retagged_with_the_callers_gamespace_is_forbidden_and_leaves_that_vm_running()
    {
        var (own, _, player) = await SeedPlayedVm();
        var (victimGamespace, victim) = await SeedGamespaceVm();
        string retagged = $"{victim.Name.Split('#')[0]}#{own.Id}";

        var response = await Client(player).PutAsync("api/vm", Body(new VmOperation { Id = retagged, Type = VmOperationType.Stop }), Ct);

        await AssertStatus(HttpStatusCode.Forbidden, response);
        Assert.Equal(VmPowerState.Running, Assert.Single(Hypervisor.VmsTagged(victimGamespace.Id)).State);
        Assert.Empty(Hypervisor.CallsMentioning(victim.Id));
    }

    // Reload host

    [Fact]
    public async Task Reload_host_asks_the_hypervisor_to_reload_that_host()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string host = $"esx-{TestData.NewId()}";

        var response = await Client(admin).PostAsync($"api/pod/{host}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.ReloadHost), host));
    }
}
