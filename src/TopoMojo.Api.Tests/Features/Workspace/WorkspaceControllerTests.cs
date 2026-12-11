// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Workspaces;

/// <summary>
/// What each <c>WorkspaceController</c> action stores, returns and asks of the hypervisor, for a caller
/// the gate admits (<see cref="WorkspaceGateTests"/> covers who that is).
/// </summary>
public class WorkspaceControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string Blue = "blue";

    private const string Red = "red";

    /// <summary>The longest name the <c>Workspaces.Name</c> column holds.</summary>
    private const int NameColumnLength = 64;

    private async Task<Data.Workspace> SeedWorkspace(string audience = "", string name = null)
    {
        var workspace = TestData.Workspace(name: name, audience: audience);
        await Seed(workspace);
        return workspace;
    }

    private Task<TestActor> Worker(string workspaceId, Permission permission) =>
        Actor().WorkerOn(workspaceId, permission).SeedAsync(Ct);

    private Task<Data.Workspace> Stored(string id) =>
        ReadBack(db => db.Workspaces.Include(w => w.Workers).Include(w => w.Templates).SingleOrDefaultAsync(w => w.Id == id, Ct));

    private void WriteDocument(string id, string text)
    {
        Directory.CreateDirectory(Path.Combine(Factory.DocRoot, id));
        File.WriteAllText(Path.Combine(Factory.DocRoot, id + ".md"), text);
        File.WriteAllText(Path.Combine(Factory.DocRoot, id, "image.png"), "png");
    }

    // List

    [Fact]
    public async Task List_returns_the_workspaces_for_the_callers_scope_and_for_everyone()
    {
        var blue = await SeedWorkspace(Blue);
        var everyone = await SeedWorkspace("everyone");
        await SeedWorkspace(Red);
        var caller = await Actor().WithScope(Blue).SeedAsync(Ct);

        var list = await Read<WorkspaceSummary[]>(await Client(caller).GetAsync("api/workspaces", Ct));

        Assert.Equal(new[] { blue.Id, everyone.Id }.Order(), list.Select(w => w.Id).Order());
    }

    [Fact]
    public async Task List_leaves_out_a_workspace_the_caller_works_on_without_its_audience()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);

        var list = await Read<WorkspaceSummary[]>(await Client(manager).GetAsync("api/workspaces", Ct));

        Assert.Empty(list);
    }

    [Fact]
    public async Task List_with_the_my_filter_returns_every_workspace_the_caller_works_on()
    {
        var managed = await SeedWorkspace();
        var viewed = await SeedWorkspace(Red);
        await SeedWorkspace("everyone");
        var caller = await Actor().WorkerOn(managed.Id, Permission.Manager).WorkerOn(viewed.Id, Permission.None).SeedAsync(Ct);

        var list = await Read<WorkspaceSummary[]>(await Client(caller).GetAsync("api/workspaces?filter=my", Ct));

        Assert.Equal(new[] { managed.Id, viewed.Id }.Order(), list.Select(w => w.Id).Order());
    }

    [Fact]
    public async Task List_for_an_administrator_returns_every_workspace()
    {
        var plain = await SeedWorkspace();
        var red = await SeedWorkspace(Red);
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var list = await Read<WorkspaceSummary[]>(await Client(admin).GetAsync("api/workspaces", Ct));

        Assert.Equal(new[] { plain.Id, red.Id }.Order(), list.Select(w => w.Id).Order());
    }

    [Fact]
    public async Task List_matches_the_term_against_the_name()
    {
        var match = await SeedWorkspace("everyone", name: $"Needle {TestData.Short()}");
        await SeedWorkspace("everyone");
        var caller = await Actor().SeedAsync(Ct);

        var list = await Read<WorkspaceSummary[]>(await Client(caller).GetAsync("api/workspaces?term=needle", Ct));

        Assert.Equal([match.Id], list.Select(w => w.Id));
    }

    [Fact]
    public async Task List_with_doc_1_returns_the_document_above_the_cut_line()
    {
        var workspace = await SeedWorkspace("everyone");
        WriteDocument(workspace.Id, "intro\n<!-- cut -->\nsecret");
        var caller = await Actor().SeedAsync(Ct);

        var list = await Read<WorkspaceSummary[]>(await Client(caller).GetAsync("api/workspaces?doc=1", Ct));

        Assert.Equal("intro\n", Assert.Single(list).Text);
    }

    [Fact]
    public async Task List_with_doc_2_returns_the_whole_document()
    {
        var workspace = await SeedWorkspace("everyone");
        WriteDocument(workspace.Id, "intro\n<!-- cut -->\nsecret");
        var caller = await Actor().SeedAsync(Ct);

        var list = await Read<WorkspaceSummary[]>(await Client(caller).GetAsync("api/workspaces?doc=2", Ct));

        Assert.Equal("intro\n<!-- cut -->\nsecret", Assert.Single(list).Text);
    }

    [Fact]
    public async Task List_takes_and_skips_in_name_order()
    {
        await SeedWorkspace("everyone", name: "A workspace");
        var second = await SeedWorkspace("everyone", name: "B workspace");
        await SeedWorkspace("everyone", name: "C workspace");
        var caller = await Actor().SeedAsync(Ct);

        var list = await Read<WorkspaceSummary[]>(await Client(caller).GetAsync("api/workspaces?skip=1&take=1", Ct));

        Assert.Equal([second.Id], list.Select(w => w.Id));
    }

    // Load

    [Fact]
    public async Task Load_returns_the_workspace_with_its_workers_templates_and_challenge()
    {
        var workspace = await SeedWorkspace();
        var template = TestData.Template(workspace.Id);
        await Seed(template);
        var editor = await Worker(workspace.Id, Permission.Editor);

        var loaded = await Read<Models.Workspace>(await Client(editor).GetAsync($"api/workspace/{workspace.Id}", Ct));

        Assert.Equal(
            (workspace.Name, editor.Id, template.Id, workspace.Challenge),
            (loaded.Name, Assert.Single(loaded.Workers).SubjectId, Assert.Single(loaded.Templates).Id, loaded.Challenge));
    }

    [Fact]
    public async Task Load_of_a_missing_workspace_is_a_validation_problem()
    {
        var caller = await Actor().SeedAsync(Ct);

        var response = await Client(caller).GetAsync($"api/workspace/{TestData.NewId()}", Ct);

        await AssertValidationProblem("id", "ResourceNotFound", response);
    }

    // Create

    [Fact]
    public async Task Create_stores_the_workspace_with_the_caller_as_its_manager()
    {
        var user = await Actor().WithWorkspaceLimit(1).SeedAsync(Ct);

        var created = await Read<Models.Workspace>(await Client(user).PostAsync(
            "api/workspace",
            Body(new NewWorkspace { Name = "Mine", Description = "About", Audience = Blue }),
            Ct));

        var stored = await Stored(created.Id);
        Assert.Equal(
            ("Mine", "About", Blue, user.Id, Permission.Manager),
            (stored.Name, stored.Description, stored.Audience, Assert.Single(stored.Workers).SubjectId, stored.Workers.Single().Permission));
    }

    [Fact]
    public async Task Create_by_a_user_replaces_the_template_scope_and_limit_it_sends_with_the_defaults()
    {
        var user = await Actor().WithWorkspaceLimit(1).SeedAsync(Ct);

        var created = await Read<Models.Workspace>(await Client(user).PostAsync(
            "api/workspace",
            Body(new NewWorkspace { Name = "Mine", TemplateScope = Blue, TemplateLimit = 9 }),
            Ct));

        var stored = await Stored(created.Id);
        Assert.Equal(("", 3), (stored.TemplateScope, stored.TemplateLimit));
    }

    [Fact]
    public async Task Create_by_a_creator_keeps_the_template_scope_and_limit_it_sends()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        var created = await Read<Models.Workspace>(await Client(creator).PostAsync(
            "api/workspace",
            Body(new NewWorkspace { Name = "Mine", TemplateScope = Blue, TemplateLimit = 9 }),
            Ct));

        var stored = await Stored(created.Id);
        Assert.Equal((Blue, 9), (stored.TemplateScope, stored.TemplateLimit));
    }

    [Fact]
    public async Task Create_makes_a_32_character_id_with_no_dashes()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        var created = await Read<Models.Workspace>(
            await Client(creator).PostAsync("api/workspace", Body(new NewWorkspace { Name = "Mine" }), Ct));

        Assert.Matches("^[0-9a-f]{32}$", created.Id);
    }

    [Fact]
    public async Task Create_without_a_name_is_a_validation_problem()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        var response = await AssertRefused(
            HttpStatusCode.BadRequest, null, () => Client(creator).PostAsync("api/workspace", Body(new NewWorkspace { Name = "" }), Ct));

        await AssertValidationProblem("model", "Missing value for required property", response);
    }

    /// <summary>A name longer than the column holds is answered with a 500 and nothing is stored.</summary>
    [Fact]
    public async Task Create_answers_a_name_longer_than_the_column_with_a_server_error()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertRefused(
            HttpStatusCode.InternalServerError,
            "Error",
            () => Client(creator).PostAsync("api/workspace", Body(new NewWorkspace { Name = new string('n', NameColumnLength + 1) }), Ct));
    }

    // Clone

    [Fact]
    public async Task Clone_names_the_copy_with_the_next_version()
    {
        var source = await SeedWorkspace(name: "Lab v2");
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        var clone = await Read<Models.Workspace>(await Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        Assert.Equal("Lab v3", (await Stored(clone.Id)).Name);
    }

    [Fact]
    public async Task Clone_appends_CLONE_to_a_name_with_no_version()
    {
        var source = await SeedWorkspace(name: "Lab");
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        var clone = await Read<Models.Workspace>(await Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        Assert.Equal("Lab-CLONE", (await Stored(clone.Id)).Name);
    }

    [Fact]
    public async Task Clone_copies_each_template_as_an_unpublished_child_with_its_own_disk_path()
    {
        var source = await SeedWorkspace(name: "Lab v1");
        var template = TestData.Template(source.Id, name: "kali v1", published: true);
        await Seed(template);
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        var clone = await Read<Models.Workspace>(await Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        var copy = Assert.Single((await Stored(clone.Id)).Templates);
        Assert.Equal(
            ("kali v2", template.Id, false, true),
            (copy.Name, copy.ParentId, copy.IsPublished, copy.Detail.Contains($"{clone.Id}/{copy.Id}")));
    }

    [Fact]
    public async Task Clone_keeps_a_linked_template_linked_to_the_same_parent()
    {
        var library = await SeedWorkspace();
        var parent = TestData.Template(library.Id, published: true);
        await Seed(parent);
        var source = await SeedWorkspace();
        var linked = TestData.Template(source.Id, linked: true, parentId: parent.Id);
        await Seed(linked);
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        var clone = await Read<Models.Workspace>(await Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        var copy = Assert.Single((await Stored(clone.Id)).Templates);
        Assert.Equal((true, parent.Id), (copy.IsLinked, copy.ParentId));
    }

    [Fact]
    public async Task Clone_copies_the_source_members_as_editors_and_makes_the_caller_its_only_manager()
    {
        var source = await SeedWorkspace();
        var manager = await Worker(source.Id, Permission.Manager);
        var editor = await Worker(source.Id, Permission.Editor);
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        var clone = await Read<Models.Workspace>(await Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        Assert.Equal(
            new[] { (creator.Id, Permission.Manager), (editor.Id, Permission.Editor), (manager.Id, Permission.Editor) }.OrderBy(w => w.Item1),
            (await Stored(clone.Id)).Workers.Select(w => (w.SubjectId, w.Permission)).OrderBy(w => w.SubjectId));
    }

    [Fact]
    public async Task Clone_leaves_the_source_members_unchanged()
    {
        var source = await SeedWorkspace();
        var manager = await Worker(source.Id, Permission.Manager);
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        Assert.Equal(
            new[] { (creator.Id, Permission.Editor), (manager.Id, Permission.Manager) }.OrderBy(w => w.Item1),
            (await Stored(source.Id)).Workers.Select(w => (w.SubjectId, w.Permission)).OrderBy(w => w.SubjectId));
    }

    /// <summary>The caller manages the clone, so it counts toward the caller's workspace limit.</summary>
    [Fact]
    public async Task Clone_under_the_workspace_limit_counts_toward_the_callers_managed_workspaces()
    {
        var source = await SeedWorkspace();
        var user = await Actor().WithWorkspaceLimit(1).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(user).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        Assert.Equal(1, await ReadBack(db => db.Workers.CountAsync(w => w.SubjectId == user.Id && w.Permission == Permission.Manager, Ct)));
    }

    [Fact]
    public async Task Clone_has_no_invite_code_and_the_source_code_still_enlists()
    {
        var source = TestData.Workspace();
        source.ShareCode = TestData.NewId();
        await Seed(source);
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);
        var joiner = await Actor().SeedAsync(Ct);

        var clone = await Read<Models.Workspace>(await Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));
        var summary = await Read<WorkspaceSummary>(await Client(joiner).PostAsync($"api/worker/{source.ShareCode}", null, Ct));

        Assert.Equal((null, source.Id), ((await Stored(clone.Id)).ShareCode, summary.Id));
    }

    /// <summary>Cloning a workspace whose name fills the column is answered with a 500 and nothing is stored.</summary>
    [Fact]
    public async Task Clone_answers_a_name_that_fills_the_column_with_a_server_error()
    {
        var source = await SeedWorkspace(name: new string('n', NameColumnLength));
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        await AssertRefused(
            HttpStatusCode.InternalServerError, "Error", () => Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));
    }

    [Fact]
    public async Task Clone_makes_no_hypervisor_call()
    {
        var source = await SeedWorkspace();
        await Seed(TestData.Template(source.Id));
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(source.Id, Permission.Editor).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(creator).PostAsync($"api/workspace/{source.Id}/clone", null, Ct));

        Assert.Empty(Hypervisor.CallsMentioning(source.Id));
    }

    // Update

    [Fact]
    public async Task Update_stores_the_restricted_fields_and_leaves_the_template_scope_and_limit()
    {
        var workspace = TestData.Workspace(templateScope: Red);
        await Seed(workspace);
        var editor = await Worker(workspace.Id, Permission.Editor);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).PutAsync("api/workspace", Body(new RestrictedChangedWorkspace
        {
            Id = workspace.Id,
            Name = "Renamed",
            Description = "New text",
            Tags = "t1",
            Author = "Someone",
            Audience = Blue,
            DurationMinutes = 30,
        }), Ct));

        var stored = await Stored(workspace.Id);
        Assert.Equal(
            ("Renamed", "New text", "t1", "Someone", Blue, 30, Red, 3),
            (stored.Name, stored.Description, stored.Tags, stored.Author, stored.Audience, stored.DurationMinutes, stored.TemplateScope, stored.TemplateLimit));
    }

    [Fact]
    public async Task Update_clears_a_field_the_body_leaves_out()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).PutAsync(
            "api/workspace", Body(new RestrictedChangedWorkspace { Id = workspace.Id, Name = "Renamed" }), Ct));

        Assert.Null((await Stored(workspace.Id)).Description);
    }

    [Fact]
    public async Task Update_without_a_name_is_a_validation_problem()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);

        var response = await AssertRefused(
            HttpStatusCode.BadRequest, null,
            () => Client(editor).PutAsync("api/workspace", Body(new RestrictedChangedWorkspace { Id = workspace.Id, Name = "" }), Ct));

        await AssertValidationProblem("model", "Missing value for required property 'name'", response);
    }

    [Fact]
    public async Task Privileged_update_stores_the_template_scope_and_limit()
    {
        var workspace = await SeedWorkspace();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(admin).PutAsync("api/workspace/priv", Body(new ChangedWorkspace
        {
            Id = workspace.Id,
            Name = "Renamed",
            TemplateScope = Blue,
            TemplateLimit = 9,
        }), Ct));

        var stored = await Stored(workspace.Id);
        Assert.Equal(("Renamed", Blue, 9), (stored.Name, stored.TemplateScope, stored.TemplateLimit));
    }

    // Delete

    [Fact]
    public async Task Delete_removes_the_workspace_its_templates_and_its_workers()
    {
        var workspace = await SeedWorkspace();
        var template = TestData.Template(workspace.Id);
        await Seed(template);
        var manager = await Worker(workspace.Id, Permission.Manager);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/workspace/{workspace.Id}", Ct));

        await using var db = NewContext();
        Assert.Equal(
            (false, false, false),
            (await db.Workspaces.AnyAsync(w => w.Id == workspace.Id, Ct),
                await db.Templates.AnyAsync(t => t.Id == template.Id, Ct),
                await db.Workers.AnyAsync(w => w.WorkspaceId == workspace.Id, Ct)));
    }

    [Fact]
    public async Task Delete_removes_the_workspaces_vms_and_its_templates_disks()
    {
        var workspace = await SeedWorkspace();
        var template = TestData.Template(workspace.Id);
        await Seed(template);
        var manager = await Worker(workspace.Id, Permission.Manager);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/workspace/{workspace.Id}", Ct));

        var disks = (VmTemplate)Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteDisks), workspace.Id)).Args[0];
        Assert.Equal(
            (1, $"[ds] {workspace.Id}/{template.Name}.vmdk"),
            (Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), workspace.Id).Length, Assert.Single(disks.Disks).Path));
    }

    [Fact]
    public async Task Delete_removes_the_workspaces_document_and_images()
    {
        var workspace = await SeedWorkspace();
        WriteDocument(workspace.Id, "# doc");
        var manager = await Worker(workspace.Id, Permission.Manager);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/workspace/{workspace.Id}", Ct));

        Assert.Equal(
            (false, false),
            (File.Exists(Path.Combine(Factory.DocRoot, workspace.Id + ".md")), Directory.Exists(Path.Combine(Factory.DocRoot, workspace.Id))));
    }

    [Fact]
    public async Task Delete_keeps_the_workspaces_gamespaces_with_no_workspace()
    {
        var workspace = await SeedWorkspace();
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId(), ended: true);
        await Seed(gamespace);
        var manager = await Worker(workspace.Id, Permission.Manager);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/workspace/{workspace.Id}", Ct));

        var stored = await ReadBack(db => db.Gamespaces.SingleOrDefaultAsync(g => g.Id == gamespace.Id, Ct));
        Assert.Null(Assert.IsType<Data.Gamespace>(stored).WorkspaceId);
    }

    [Fact]
    public async Task Delete_leaves_the_favorites_of_the_deleted_workspace()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);
        await Seed(new Data.WorkspaceFavorite { UserId = manager.Id, WorkspaceId = workspace.Id });

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/workspace/{workspace.Id}", Ct));

        Assert.True(await ReadBack(db => db.WorkspaceFavorites.AnyAsync(f => f.WorkspaceId == workspace.Id, Ct)));
    }

    /// <summary>When the hypervisor fails to remove the VMs the delete is refused and the workspace stays.</summary>
    [Fact]
    public async Task Delete_keeps_the_workspace_when_the_hypervisor_fails()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);
        Hypervisor.FailWhen(nameof(IHypervisorService.DeleteAll), workspace.Id, new InvalidOperationException("pod down"));

        var response = await Client(manager).DeleteAsync($"api/workspace/{workspace.Id}", Ct);

        await AssertError(HttpStatusCode.BadRequest, "InvalidOperation", response);
        Assert.NotNull(await Stored(workspace.Id));
    }

    // Isos, nets, stats, templates

    [Fact]
    public async Task Isos_returns_what_the_hypervisor_lists_for_the_workspace()
    {
        var workspace = await SeedWorkspace();
        Hypervisor.SetIsos(workspace.Id, "a.iso", "b.iso");
        var editor = await Worker(workspace.Id, Permission.Editor);

        var options = await Read<VmOptions>(await Client(editor).GetAsync($"api/workspace/{workspace.Id}/isos", Ct));

        Assert.Equal(["a.iso", "b.iso"], options.Iso);
    }

    [Fact]
    public async Task Nets_returns_what_the_hypervisor_lists_for_the_workspace()
    {
        var workspace = await SeedWorkspace();
        Hypervisor.SetNets(workspace.Id, "lan", "wan");
        var editor = await Worker(workspace.Id, Permission.Editor);

        var options = await Read<VmOptions>(await Client(editor).GetAsync($"api/workspace/{workspace.Id}/nets", Ct));

        Assert.Equal(["lan", "wan"], options.Net);
    }

    [Fact]
    public async Task Stats_count_the_gamespaces_that_have_not_ended()
    {
        var workspace = TestData.Workspace();
        workspace.LaunchCount = 7;
        await Seed(
            workspace,
            TestData.Gamespace(workspace, managerId: TestData.NewId()),
            TestData.Gamespace(workspace, managerId: TestData.NewId(), started: false),
            TestData.Gamespace(workspace, managerId: TestData.NewId(), ended: true));
        var editor = await Worker(workspace.Id, Permission.Editor);

        var stats = await Read<WorkspaceStats>(await Client(editor).GetAsync($"api/workspace/{workspace.Id}/stats", Ct));

        Assert.Equal((2, 7), (stats.ActiveGamespaceCount, stats.LaunchCount));
    }

    [Fact]
    public async Task Templates_returns_the_templates_whose_audience_matches_the_template_scope_or_the_callers_scope()
    {
        var workspace = TestData.Workspace(templateScope: Blue);
        var library = TestData.Workspace();
        var forScope = TestData.Template(library.Id, audience: Blue);
        var forCaller = TestData.Template(library.Id, audience: Red);
        var forNobody = TestData.Template(library.Id, audience: "green");
        await Seed(workspace, library, forScope, forCaller, forNobody);
        var editor = await Actor().WithScope(Red).WorkerOn(workspace.Id, Permission.Editor).SeedAsync(Ct);

        var templates = await Read<TemplateSummary[]>(await Client(editor).GetAsync($"api/workspace/{workspace.Id}/templates", Ct));

        Assert.Equal(new[] { forScope.Id, forCaller.Id }.Order(), templates.Select(t => t.Id).Order());
    }

    // Kill games

    [Fact]
    public async Task Kill_games_deletes_the_running_gamespaces_and_their_vms_and_keeps_the_ended_ones()
    {
        var workspace = TestData.Workspace();
        var running = TestData.Gamespace(workspace, managerId: TestData.NewId());
        var ended = TestData.Gamespace(workspace, managerId: TestData.NewId(), ended: true);
        await Seed(workspace, running, ended);
        var editor = await Worker(workspace.Id, Permission.Editor);

        var stats = await Read<WorkspaceStats>(await Client(editor).DeleteAsync($"api/workspace/{workspace.Id}/games", Ct));

        await using var db = NewContext();
        Assert.Equal(
            (false, true, 1, 0, 0),
            (await db.Gamespaces.AnyAsync(g => g.Id == running.Id, Ct),
                await db.Gamespaces.AnyAsync(g => g.Id == ended.Id, Ct),
                Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), running.Id).Length,
                Hypervisor.CallsMentioning(ended.Id).Length,
                stats.ActiveGamespaceCount));
    }

    // Invite and enlist

    [Fact]
    public async Task Invite_replaces_the_share_code()
    {
        var workspace = TestData.Workspace();
        workspace.ShareCode = TestData.NewId();
        await Seed(workspace);
        var manager = await Worker(workspace.Id, Permission.Manager);

        var code = await Read<JoinCode>(await Client(manager).PutAsync($"api/workspace/{workspace.Id}/invite", null, Ct));

        Assert.Equal((workspace.Id, code.Code), (code.Id, (await Stored(workspace.Id)).ShareCode));
        Assert.NotEqual(workspace.ShareCode, code.Code);
    }

    [Fact]
    public async Task Become_worker_adds_the_caller_as_an_editor()
    {
        var workspace = TestData.Workspace();
        workspace.ShareCode = TestData.NewId();
        await Seed(workspace);
        await Worker(workspace.Id, Permission.Manager);
        var caller = await Actor().SeedAsync(Ct);

        var summary = await Read<WorkspaceSummary>(await Client(caller).PostAsync($"api/worker/{workspace.ShareCode}", null, Ct));

        var worker = (await Stored(workspace.Id)).Workers.Single(w => w.SubjectId == caller.Id);
        Assert.Equal((workspace.Id, Permission.Editor, caller.Name), (summary.Id, worker.Permission, worker.SubjectName));
    }

    [Fact]
    public async Task Become_worker_makes_the_first_worker_the_manager()
    {
        var workspace = TestData.Workspace();
        workspace.ShareCode = TestData.NewId();
        await Seed(workspace);
        var caller = await Actor().SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(caller).PostAsync($"api/worker/{workspace.ShareCode}", null, Ct));

        Assert.Equal(Permission.Manager, Assert.Single((await Stored(workspace.Id)).Workers).Permission);
    }

    [Fact]
    public async Task Become_worker_keeps_the_permission_of_a_caller_who_already_works_there()
    {
        var workspace = TestData.Workspace();
        workspace.ShareCode = TestData.NewId();
        await Seed(workspace);
        await Worker(workspace.Id, Permission.Manager);
        var viewer = await Worker(workspace.Id, Permission.None);

        await AssertStatus(HttpStatusCode.OK, await Client(viewer).PostAsync($"api/worker/{workspace.ShareCode}", null, Ct));

        Assert.Equal(Permission.None, (await Stored(workspace.Id)).Workers.Single(w => w.SubjectId == viewer.Id).Permission);
    }

    // Remove worker

    [Fact]
    public async Task Remove_worker_refuses_to_remove_the_last_manager()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);

        await AssertRefused(
            HttpStatusCode.BadRequest, "ActionForbidden",
            () => Client(manager).DeleteAsync($"api/workspace/{workspace.Id}/worker/{manager.Id}", Ct), workspace.Id);
    }

    [Fact]
    public async Task Remove_worker_lets_a_manager_remove_another_manager()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);
        var other = await Worker(workspace.Id, Permission.Manager);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/workspace/{workspace.Id}/worker/{other.Id}", Ct));

        Assert.Equal([manager.Id], (await Stored(workspace.Id)).Workers.Select(w => w.SubjectId));
    }

    [Fact]
    public async Task Remove_worker_lets_an_administrator_remove_the_last_manager()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(admin).DeleteAsync($"api/workspace/{workspace.Id}/worker/{manager.Id}", Ct));

        Assert.Empty((await Stored(workspace.Id)).Workers);
    }

    [Fact]
    public async Task Remove_worker_of_someone_who_does_not_work_there_changes_nothing()
    {
        var workspace = await SeedWorkspace();
        var manager = await Worker(workspace.Id, Permission.Manager);

        await AssertRefused(
            HttpStatusCode.OK, null,
            () => Client(manager).DeleteAsync($"api/workspace/{workspace.Id}/worker/{TestData.NewId()}", Ct), workspace.Id);
    }

    // Challenge spec

    [Fact]
    public async Task Get_challenge_returns_the_stored_spec()
    {
        var workspace = TestData.Workspace(challenge: TestData.Challenge(TestData.Question("42", weight: 1)));
        await Seed(workspace);
        var editor = await Worker(workspace.Id, Permission.Editor);

        var spec = await Read<ChallengeSpec>(await Client(editor).GetAsync($"api/challenge/{workspace.Id}", Ct));

        Assert.Equal("42", spec.Variants.Single().Sections.Single().Questions.Single().Answer);
    }

    [Fact]
    public async Task Get_challenge_of_a_workspace_with_no_spec_returns_an_empty_spec()
    {
        var workspace = TestData.Workspace();
        workspace.Challenge = null;
        await Seed(workspace);
        var editor = await Worker(workspace.Id, Permission.Editor);

        var spec = await Read<ChallengeSpec>(await Client(editor).GetAsync($"api/challenge/{workspace.Id}", Ct));

        Assert.Empty(spec.Variants);
    }

    [Fact]
    public async Task Put_challenge_clears_the_first_sections_prerequisites_and_trims_section_names()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);
        var first = TestData.Section(TestData.Question("a"));
        first.Name = "  First  ";
        first.PreReqPrevSection = 50;
        first.PreReqTotal = 50;
        var second = TestData.Section(TestData.Question("b"));
        second.Name = "   ";
        second.PreReqPrevSection = 50;
        var spec = TestData.Challenge();
        spec.Variants.Single().Sections = [first, second];

        await AssertStatus(HttpStatusCode.OK, await Client(editor).PutAsync($"api/challenge/{workspace.Id}", Body(spec), Ct));

        var sections = TestData.StoredChallenge(await Stored(workspace.Id)).Variants.Single().Sections.ToArray();
        Assert.Equal(
            ("First", 0d, 0d, (string)null, 50d),
            (sections[0].Name, sections[0].PreReqPrevSection, sections[0].PreReqTotal, sections[1].Name, sections[1].PreReqPrevSection));
    }

    /// <summary>A variant with no sections is answered with a 500 and the stored spec is left as it was.</summary>
    [Fact]
    public async Task Put_challenge_answers_a_variant_with_no_sections_with_a_server_error()
    {
        var workspace = await SeedWorkspace();
        var editor = await Worker(workspace.Id, Permission.Editor);
        var spec = TestData.Challenge();
        spec.Variants.Single().Sections = [];

        await AssertRefused(
            HttpStatusCode.InternalServerError, "Error", () => Client(editor).PutAsync($"api/challenge/{workspace.Id}", Body(spec), Ct));
    }
}
