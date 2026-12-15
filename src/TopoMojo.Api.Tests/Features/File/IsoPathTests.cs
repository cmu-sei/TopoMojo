// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Files;

/// <summary>
/// Which ISO paths a template save (<c>PUT api/template</c>), a challenge save (<c>PUT api/challenge/{id}</c>)
/// and a VM change (<c>PUT api/vm/{id}/change</c>) accept, and what a deploy does with a stored path.
/// </summary>
public class IsoPathTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string Public = "00000000-0000-0000-0000-000000000000";

    private static string[] MalformedPaths(string folder) =>
    [
        $"{folder}/../other/answers.iso",
        $"[iso] {folder}/tools.iso",
        $"/{folder}/tools.iso",
        $"{folder}\\tools.iso",
    ];

    // Template save

    private async Task<(Data.Workspace Workspace, Data.Template Template, TestActor Editor)> SeedTemplate(UserRole role = UserRole.User)
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id);
        await Seed(workspace, template);
        var editor = await Actor().WithRole(role).WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        return (workspace, template, editor);
    }

    private Task<HttpResponseMessage> SaveTemplateIso(TestActor caller, Data.Template template, string iso) =>
        Client(caller).PutAsync("api/template", Body(new ChangedTemplate { Id = template.Id, Name = template.Name, Iso = iso }), Ct);

    private Task<string> StoredTemplateIso(string id) =>
        ReadBack(db => db.Templates.Where(t => t.Id == id).Select(t => t.Iso).SingleAsync(Ct));

    [Fact]
    public async Task Template_save_accepts_an_iso_in_its_workspaces_folder()
    {
        var (workspace, template, editor) = await SeedTemplate();

        await AssertStatus(HttpStatusCode.OK, await SaveTemplateIso(editor, template, $"{workspace.Id}/tools.iso"));

        Assert.Equal($"{workspace.Id}/tools.iso", await StoredTemplateIso(template.Id));
    }

    [Fact]
    public async Task Template_save_accepts_an_iso_in_the_public_folder()
    {
        var (_, template, editor) = await SeedTemplate();

        await AssertStatus(HttpStatusCode.OK, await SaveTemplateIso(editor, template, $"{Public}/kali.iso"));

        Assert.Equal($"{Public}/kali.iso", await StoredTemplateIso(template.Id));
    }

    [Fact]
    public async Task Template_save_refuses_malformed_iso_paths()
    {
        var (workspace, template, editor) = await SeedTemplate();

        foreach (string path in MalformedPaths(workspace.Id))
            await AssertRefused(HttpStatusCode.BadRequest, "ActionForbidden", () => SaveTemplateIso(editor, template, path));
    }

    [Fact]
    public async Task Template_save_refuses_another_workspaces_folder_for_a_builder()
    {
        var (_, template, builder) = await SeedTemplate(UserRole.Builder);
        string other = TestData.NewId();

        await AssertRefused(HttpStatusCode.BadRequest, "ActionForbidden", () => SaveTemplateIso(builder, template, $"{other}/answers.iso"));
    }

    [Fact]
    public async Task Template_save_accepts_any_iso_path_from_an_administrator()
    {
        var (_, template, _) = await SeedTemplate();
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string path = $"{TestData.NewId()}/../answers.iso";

        await AssertStatus(HttpStatusCode.OK, await SaveTemplateIso(administrator, template, path));

        Assert.Equal(path, await StoredTemplateIso(template.Id));
    }

    /// <summary>A path already stored (set by an administrator, or before the rule) doesn't block other edits.</summary>
    [Fact]
    public async Task Template_save_keeps_an_unchanged_stored_iso_path()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id);
        template.Iso = $"{TestData.NewId()}/legacy.iso";
        await Seed(workspace, template);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await SaveTemplateIso(editor, template, template.Iso));
    }

    // Challenge save

    private static ChallengeSpec ChallengeWithIso(string file) =>
        new()
        {
            Text = "Challenge text",
            Variants = [new VariantSpec { Text = "v1", Iso = new IsoSpec { File = file, Targets = "kali" }, Sections = [TestData.Section(TestData.Question("a"))] }]
        };

    private async Task<(Data.Workspace Workspace, TestActor Editor)> SeedChallengeWorkspace(UserRole role = UserRole.User)
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var editor = await Actor().WithRole(role).WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        return (workspace, editor);
    }

    private Task<HttpResponseMessage> SaveChallengeIso(TestActor caller, Data.Workspace workspace, string file) =>
        Client(caller).PutAsync($"api/challenge/{workspace.Id}", Body(ChallengeWithIso(file)), Ct);

    private async Task<string> StoredChallengeIso(string workspaceId) =>
        TestData.StoredChallenge(await ReadBack(db => db.Workspaces.SingleAsync(w => w.Id == workspaceId, Ct)))
            .Variants.Single().Iso?.File;

    [Fact]
    public async Task Challenge_save_refuses_an_iso_in_another_workspaces_folder()
    {
        var (workspace, editor) = await SeedChallengeWorkspace();
        string other = TestData.NewId();

        await AssertRefused(HttpStatusCode.BadRequest, "ActionForbidden", () => SaveChallengeIso(editor, workspace, $"{other}/answers.iso"));
    }

    [Fact]
    public async Task Challenge_save_refuses_malformed_iso_paths()
    {
        var (workspace, editor) = await SeedChallengeWorkspace();

        foreach (string path in MalformedPaths(workspace.Id))
            await AssertRefused(HttpStatusCode.BadRequest, "ActionForbidden", () => SaveChallengeIso(editor, workspace, path));
    }

    [Fact]
    public async Task Challenge_save_refuses_another_workspaces_folder_for_a_builder()
    {
        var (workspace, builder) = await SeedChallengeWorkspace(UserRole.Builder);

        await AssertRefused(HttpStatusCode.BadRequest, "ActionForbidden", () => SaveChallengeIso(builder, workspace, $"{TestData.NewId()}/answers.iso"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Challenge_save_accepts_its_workspaces_folder_and_the_public_folder(bool isPublic)
    {
        var (workspace, editor) = await SeedChallengeWorkspace();
        string path = isPublic ? $"{Public}/tools.iso" : $"{workspace.Id}/tools.iso";

        await AssertStatus(HttpStatusCode.OK, await SaveChallengeIso(editor, workspace, path));

        Assert.Equal(path, await StoredChallengeIso(workspace.Id));
    }

    [Fact]
    public async Task Challenge_save_accepts_any_iso_path_from_an_administrator()
    {
        var (workspace, _) = await SeedChallengeWorkspace();
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string path = $"{TestData.NewId()}/answers.iso";

        await AssertStatus(HttpStatusCode.OK, await SaveChallengeIso(administrator, workspace, path));

        Assert.Equal(path, await StoredChallengeIso(workspace.Id));
    }

    [Fact]
    public async Task Challenge_save_keeps_an_unchanged_stored_iso_path()
    {
        string legacy = $"{TestData.NewId()}/legacy.iso";
        var workspace = TestData.Workspace(challenge: ChallengeWithIso(legacy));
        await Seed(workspace);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await SaveChallengeIso(editor, workspace, legacy));
    }

    [Fact]
    public async Task Challenge_save_replaces_an_empty_stored_challenge()
    {
        var workspace = TestData.Workspace();
        workspace.Challenge = "";
        await Seed(workspace);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await SaveChallengeIso(editor, workspace, $"{workspace.Id}/tools.iso"));

        Assert.Equal($"{workspace.Id}/tools.iso", await StoredChallengeIso(workspace.Id));
    }

    [Fact]
    public async Task Challenge_save_replaces_a_stored_challenge_with_a_missing_variant()
    {
        var workspace = TestData.Workspace();
        workspace.Challenge = "{\"variants\":[null]}";
        await Seed(workspace);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await SaveChallengeIso(editor, workspace, $"{workspace.Id}/tools.iso"));

        Assert.Equal($"{workspace.Id}/tools.iso", await StoredChallengeIso(workspace.Id));
    }

    // Workspace create

    private Task<HttpResponseMessage> CreateWorkspaceWithIso(TestActor caller, string name, string file) =>
        Client(caller).PostAsync("api/workspace", Body(new NewWorkspace
        {
            Name = name,
            Challenge = JsonSerializer.Serialize(ChallengeWithIso(file), TestData.ChallengeJson)
        }), Ct);

    private Task<bool> WorkspaceNamed(string name) =>
        ReadBack(db => db.Workspaces.AnyAsync(w => w.Name == name, Ct));

    private async Task<string> StoredChallengeIsoNamed(string name) =>
        TestData.StoredChallenge(await ReadBack(db => db.Workspaces.SingleAsync(w => w.Name == name, Ct)))
            .Variants.Single().Iso?.File;

    [Fact]
    public async Task Workspace_create_refuses_a_challenge_iso_outside_the_public_folder()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);
        string name = $"iso-{TestData.NewId()}";

        await AssertRefused(HttpStatusCode.BadRequest, "ActionForbidden", () => CreateWorkspaceWithIso(creator, name, $"{TestData.NewId()}/answers.iso"));

        Assert.False(await WorkspaceNamed(name));
    }

    [Fact]
    public async Task Workspace_create_accepts_a_challenge_iso_in_the_public_folder()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);
        string name = $"iso-{TestData.NewId()}";

        await AssertStatus(HttpStatusCode.OK, await CreateWorkspaceWithIso(creator, name, $"{Public}/tools.iso"));

        Assert.Equal($"{Public}/tools.iso", await StoredChallengeIsoNamed(name));
    }

    [Fact]
    public async Task Workspace_create_accepts_any_challenge_iso_from_an_administrator()
    {
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string name = $"iso-{TestData.NewId()}";
        string path = $"{TestData.NewId()}/answers.iso";

        await AssertStatus(HttpStatusCode.OK, await CreateWorkspaceWithIso(administrator, name, path));

        Assert.Equal(path, await StoredChallengeIsoNamed(name));
    }

    /// <summary>
    /// A challenge that isn't a spec, or whose variant is missing, names no ISO; it is stored as it was before
    /// the ISO rule.
    /// </summary>
    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"variants\":[null]}")]
    public async Task Workspace_create_stores_a_challenge_that_is_not_a_spec(string challenge)
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);
        string name = $"iso-{TestData.NewId()}";

        await AssertStatus(HttpStatusCode.OK, await Client(creator).PostAsync("api/workspace", Body(new NewWorkspace { Name = name, Challenge = challenge }), Ct));

        Assert.Equal(challenge, await ReadBack(db => db.Workspaces.Where(w => w.Name == name).Select(w => w.Challenge).SingleAsync(Ct)));
    }

    // VM change

    /// <summary>
    /// A gamespace whose workspace has a template <c>kali</c> (ISO <paramref name="templateIso"/>), its
    /// deployed VM, and a player. The challenge mounts <paramref name="challengeIso"/> on <c>kali</c>.
    /// </summary>
    private async Task<(Data.Workspace Workspace, Data.Gamespace Gamespace, TopoMojo.Hypervisor.Vm Vm, TestActor Player)> SeedPlayedVm(
        string templateIso = null,
        string challengeIso = null,
        UserRole role = UserRole.User)
    {
        var workspace = TestData.Workspace(challenge: challengeIso is null ? null : ChallengeWithIso(challengeIso));
        var template = TestData.Template(workspace.Id, name: "kali");
        template.Iso = templateIso;
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(workspace, template, gamespace);
        var vm = Hypervisor.AddVm("kali", gamespace.Id);
        var player = await Actor().WithRole(role).PlayerOn(gamespace.Id).SeedAsync(Ct);

        return (workspace, gamespace, vm, player);
    }

    private Task<HttpResponseMessage> ChangeIso(TestActor caller, TopoMojo.Hypervisor.Vm vm, string iso) =>
        Client(caller).PutAsync($"api/vm/{vm.Id}/change", Body(new VmKeyValue { Key = "iso", Value = iso }), Ct);

    private string ChangedIso(TopoMojo.Hypervisor.Vm vm) =>
        ((VmKeyValue)Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.ChangeConfiguration), vm.Id)).Args[1]).Value;

    private async Task AssertIsoRefused(TestActor caller, TopoMojo.Hypervisor.Vm vm, string iso)
    {
        await AssertRefused(HttpStatusCode.BadRequest, "ActionForbidden", () => ChangeIso(caller, vm, iso));
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.ChangeConfiguration), vm.Id));
    }

    [Fact]
    public async Task Vm_change_accepts_an_iso_in_the_gamespaces_folder()
    {
        var (_, gamespace, vm, player) = await SeedPlayedVm();

        await AssertStatus(HttpStatusCode.OK, await ChangeIso(player, vm, $"{gamespace.Id}/tools.iso"));

        Assert.Equal($"{gamespace.Id}/tools.iso", ChangedIso(vm));
    }

    [Fact]
    public async Task Vm_change_accepts_an_iso_in_the_public_folder()
    {
        var (_, _, vm, player) = await SeedPlayedVm();

        await AssertStatus(HttpStatusCode.OK, await ChangeIso(player, vm, $"{Public}/kali.iso"));

        Assert.Equal($"{Public}/kali.iso", ChangedIso(vm));
    }

    [Fact]
    public async Task Vm_change_accepts_an_eject()
    {
        var (_, _, vm, player) = await SeedPlayedVm();

        await AssertStatus(HttpStatusCode.OK, await ChangeIso(player, vm, ""));
    }

    [Fact]
    public async Task Vm_change_accepts_the_iso_its_template_deployed_with()
    {
        string workspaceIso = $"{TestData.NewId()}/template.iso";
        var (_, _, vm, player) = await SeedPlayedVm(templateIso: workspaceIso);

        await AssertStatus(HttpStatusCode.OK, await ChangeIso(player, vm, workspaceIso));
    }

    [Fact]
    public async Task Vm_change_accepts_the_challenge_iso_that_targets_it()
    {
        string challengeIso = $"{TestData.NewId()}/challenge.iso";
        var (_, _, vm, player) = await SeedPlayedVm(challengeIso: challengeIso);

        await AssertStatus(HttpStatusCode.OK, await ChangeIso(player, vm, challengeIso));
    }

    /// <summary>The hypervisor reads a <c>:&lt;drive&gt;</c> suffix as the drive to change; the path before it is checked.</summary>
    [Fact]
    public async Task Vm_change_accepts_a_drive_selector_on_an_allowed_iso_and_on_an_eject()
    {
        string deployedIso = $"{TestData.NewId()}/template.iso";
        var (_, gamespace, vm, player) = await SeedPlayedVm(templateIso: deployedIso);

        foreach (string value in new[] { $"{gamespace.Id}/tools.iso:1", $"{deployedIso}:1", ":1" })
            await AssertStatus(HttpStatusCode.OK, await ChangeIso(player, vm, value));
    }

    [Fact]
    public async Task Vm_change_refuses_another_workspaces_iso_with_a_drive_selector()
    {
        var (_, _, vm, player) = await SeedPlayedVm();

        await AssertIsoRefused(player, vm, $"{TestData.NewId()}/answers.iso:1");
    }

    /// <summary>The workspace folder can hold ISOs for hidden VMs and other variants, so a gamespace VM can't mount them.</summary>
    [Fact]
    public async Task Vm_change_refuses_another_iso_in_the_workspaces_folder_on_a_gamespace_vm()
    {
        var (workspace, _, vm, player) = await SeedPlayedVm();

        await AssertIsoRefused(player, vm, $"{workspace.Id}/answers.iso");
    }

    [Fact]
    public async Task Vm_change_refuses_malformed_iso_paths()
    {
        var (_, gamespace, vm, player) = await SeedPlayedVm();

        foreach (string path in MalformedPaths(gamespace.Id))
            await AssertIsoRefused(player, vm, path);
    }

    [Fact]
    public async Task Vm_change_refuses_another_workspaces_folder_for_a_builder()
    {
        var (_, _, vm, builder) = await SeedPlayedVm(role: UserRole.Builder);

        await AssertIsoRefused(builder, vm, $"{TestData.NewId()}/answers.iso");
    }

    [Fact]
    public async Task Vm_change_accepts_any_iso_path_from_an_administrator()
    {
        var (workspace, _, vm, _) = await SeedPlayedVm();
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await ChangeIso(administrator, vm, $"{workspace.Id}/answers.iso"));
    }

    [Fact]
    public async Task Vm_change_on_a_workspace_vm_accepts_the_workspaces_folder()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var vm = Hypervisor.AddVm("kali", workspace.Id);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await ChangeIso(editor, vm, $"{workspace.Id}/tools.iso"));
    }

    // Deploy

    private async Task<VmTemplate> StartAndReadDeployedKali(Data.Gamespace gamespace)
    {
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        await AssertStatus(HttpStatusCode.OK, await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/start", null, Ct));

        var deploy = Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.Deploy), gamespace.Id));

        return ((DeploymentContext)deploy.Args[0]).Templates.Single(t => t.Name == "kali");
    }

    private async Task<Data.Gamespace> SeedUnstartedGamespace(string templateIso)
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id, name: "kali");
        template.Iso = templateIso;
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId(), started: false);
        await Seed(workspace, template, gamespace);

        return gamespace;
    }

    /// <summary>
    /// A player registers for a workspace whose challenge mounts <c>&lt;workspace&gt;/##iso##</c> on
    /// <c>kali</c>, with the transform <c>iso</c> = <paramref name="transform"/>; returns the stored
    /// gamespace's challenge ISO path.
    /// </summary>
    private async Task<(Data.Workspace Workspace, string Iso)> RegisterWithIsoTransform(string transform)
    {
        var workspace = TestData.Workspace(audience: "everyone");
        var spec = ChallengeWithIso($"{workspace.Id}/##iso##");
        spec.Transforms = [new StringKeyValue { Key = "iso", Value = transform }];
        workspace.Challenge = JsonSerializer.Serialize(spec, TestData.ChallengeJson);
        await Seed(workspace, TestData.Template(workspace.Id, name: "kali"));
        var player = await Actor().SeedAsync(Ct);

        var response = await Client(player).PostAsync("api/gamespace", Body(TestData.Registration(workspace.Id)), Ct);
        var state = await Read<GameState>(response);
        var stored = TestData.StoredChallenge(await StoredGamespace(state.Id));

        return (workspace, stored.Challenge.Iso.File);
    }

    [Fact]
    public async Task Registration_keeps_a_challenge_iso_a_transform_picks_in_its_workspaces_folder()
    {
        var (workspace, iso) = await RegisterWithIsoTransform("list:1:b.iso");

        Assert.Equal($"{workspace.Id}/b.iso", iso);
    }

    /// <summary>A transform may fill in the folder with the gamespace's own id, for an ISO staged there.</summary>
    [Fact]
    public async Task Registration_keeps_a_challenge_iso_a_transform_puts_in_the_gamespaces_folder()
    {
        var workspace = TestData.Workspace(audience: "everyone");
        var spec = ChallengeWithIso("##gs##/staged.iso");
        spec.Transforms = [new StringKeyValue { Key = "gs", Value = "id" }];
        workspace.Challenge = JsonSerializer.Serialize(spec, TestData.ChallengeJson);
        await Seed(workspace, TestData.Template(workspace.Id, name: "kali"));
        var player = await Actor().SeedAsync(Ct);

        var state = await Read<GameState>(await Client(player).PostAsync("api/gamespace", Body(TestData.Registration(workspace.Id)), Ct));

        Assert.Equal($"{state.Id}/staged.iso", TestData.StoredChallenge(await StoredGamespace(state.Id)).Challenge.Iso.File);
    }

    [Fact]
    public async Task Registration_drops_a_challenge_iso_a_transform_moves_to_another_folder()
    {
        var (_, iso) = await RegisterWithIsoTransform($"list:1:[iso]{TestData.NewId()}/answers.iso");

        Assert.True(string.IsNullOrEmpty(iso));
    }

    /// <summary>
    /// A player registers, with grader url <paramref name="graderUrl"/>, for a workspace whose challenge ISO
    /// targets <c>kali ##u##</c>, with the transform <c>u</c> = <c>grader_url</c>; returns the stored
    /// gamespace's challenge ISO.
    /// </summary>
    private async Task<IsoSpec> RegisterWithGraderUrlInTargets(string graderUrl)
    {
        var workspace = TestData.Workspace(audience: "everyone");
        var spec = ChallengeWithIso("");
        spec.Variants.Single().Iso.Targets = "kali ##u##";
        spec.Transforms = [new StringKeyValue { Key = "u", Value = "grader_url" }];
        workspace.Challenge = JsonSerializer.Serialize(spec, TestData.ChallengeJson);
        await Seed(workspace, TestData.Template(workspace.Id, name: "kali"));
        var player = await Actor().SeedAsync(Ct);
        var registration = TestData.Registration(workspace.Id);
        registration.GraderUrl = graderUrl;

        var state = await Read<GameState>(await Client(player).PostAsync("api/gamespace", Body(registration), Ct));

        return TestData.StoredChallenge(await StoredGamespace(state.Id)).Challenge.Iso;
    }

    [Fact]
    public async Task Registration_keeps_a_transform_value_inside_the_challenge_field_it_fills_in()
    {
        string injected = $"\",\"file\":\"{TestData.NewId()}/answers.iso";

        var iso = await RegisterWithGraderUrlInTargets(injected);

        Assert.True(string.IsNullOrEmpty(iso.File));
        Assert.Equal($"kali {injected}", iso.Targets);
    }

    [Fact]
    public async Task Registration_fills_in_a_transform_value_unchanged()
    {
        const string url = "https://grader.test/api/grade?a=1&b=<2>+c é \\share \"quoted\"";

        var iso = await RegisterWithGraderUrlInTargets(url);

        Assert.Equal($"kali {url}", iso.Targets);
    }

    /// <summary>
    /// A transform value filled into a template's detail (its VM definition, as JSON) stays inside the string
    /// it fills in, so a grader url from the registration can't add a disk from another workspace.
    /// </summary>
    [Fact]
    public async Task Deploy_keeps_a_transform_value_inside_the_template_detail_field_it_fills_in()
    {
        var workspace = TestData.Workspace(audience: "everyone");
        var spec = TestData.Challenge(TestData.Question("a"));
        spec.Transforms = [new StringKeyValue { Key = "u", Value = "grader_url" }];
        workspace.Challenge = JsonSerializer.Serialize(spec, TestData.ChallengeJson);
        var detail = JsonSerializer.Deserialize<VmTemplate>(TestData.VSphereDetail(workspace.Id, "kali"));
        detail.Disks[0].Controller = "lsilogic##u##";
        var kali = TestData.Template(workspace.Id, name: "kali", detail: JsonSerializer.Serialize(detail));
        await Seed(workspace, kali);
        var player = await Actor().SeedAsync(Ct);
        var registration = TestData.Registration(workspace.Id);
        string other = TestData.NewId();
        registration.GraderUrl = $"\",\"path\":\"[ds] {other}/secret.vmdk";

        var state = await Read<GameState>(await Client(player).PostAsync("api/gamespace", Body(registration), Ct));
        await AssertStatus(HttpStatusCode.OK, await Client(player).PostAsync($"api/gamespace/{state.Id}/start", null, Ct));

        var deploy = Hypervisor.CallsTo(nameof(IHypervisorService.Deploy), state.Id).Last();
        var disk = ((DeploymentContext)deploy.Args[0]).Templates.Single(t => t.Name == "kali").Disks.Single();
        Assert.Equal($"lsilogic{registration.GraderUrl}", disk.Controller);
        Assert.Contains(workspace.Id, disk.Path);
        Assert.DoesNotContain(other, disk.Path);
    }

    [Fact]
    public async Task Gamespace_deploy_mounts_a_stored_iso_in_another_workspaces_folder()
    {
        string iso = $"{TestData.NewId()}/legacy.iso";
        var gamespace = await SeedUnstartedGamespace(iso);

        var kali = await StartAndReadDeployedKali(gamespace);

        Assert.Equal(iso, kali.Iso);
    }

    [Fact]
    public async Task Gamespace_deploy_mounts_no_iso_for_a_stored_path_with_a_parent_segment()
    {
        var gamespace = await SeedUnstartedGamespace($"{TestData.NewId()}/../vms/disk.vmdk");

        var kali = await StartAndReadDeployedKali(gamespace);

        Assert.True(string.IsNullOrEmpty(kali.Iso));
    }

    [Fact]
    public async Task Workspace_vm_deploy_mounts_no_iso_for_a_stored_path_with_a_parent_segment()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id, name: "kali");
        template.Iso = $"{workspace.Id}/../vms/disk.vmdk";
        await Seed(workspace, template);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).PostAsync($"api/vm-template/{template.Id}", null, Ct));

        var deploy = Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.Deploy), workspace.Id));
        Assert.True(string.IsNullOrEmpty(((VmTemplate)deploy.Args[0]).Iso));
    }
}
