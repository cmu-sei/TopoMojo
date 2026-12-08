// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;
using TemplateModel = TopoMojo.Api.Models.Template;

namespace TopoMojo.Api.Tests.Features.Templates;

/// <summary>
/// What <c>TemplateController</c>'s routes store, return and ask of the hypervisor. Callers are the least
/// a route admits: a worker on the template's workspace, or an administrator for the detail routes.
/// </summary>
public class TemplateControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    /// <summary>How a template detail is read back: the stored JSON in any letter case.</summary>
    private static readonly JsonSerializerOptions DetailJson = new(JsonSerializerDefaults.Web);

    /// <summary>The longest template name the schema stores (<c>Templates.Name</c> is 64 characters).</summary>
    private const int NameLimit = 64;

    private const string Placeholder = "00000000-0000-0000-0000-000000000000";

    private Task<TestActor> Editor(Data.Workspace workspace) =>
        Actor().WorkerOn(workspace.Id, Permission.Editor).SeedAsync(Ct);

    private Task<TestActor> Admin() => Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

    private Task<Data.Template> Stored(string id) =>
        ReadBack(db => db.Templates.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, Ct));

    private async Task<VmTemplate> StoredDetail(string id) =>
        JsonSerializer.Deserialize<VmTemplate>((await Stored(id)).Detail, DetailJson);

    private static StringContent RawJson(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task List_shows_a_user_only_published_templates()
    {
        var (_, published) = await SeedWorkspaceTemplate(published: true);
        await SeedWorkspaceTemplate();
        var user = await Actor().SeedAsync(Ct);

        var list = await Read<TemplateSummary[]>(await Client(user).GetAsync("api/templates", Ct));

        Assert.Equal([published.Id], list.Select(t => t.Id));
    }

    [Fact]
    public async Task List_shows_an_administrator_unpublished_templates_too()
    {
        var (_, published) = await SeedWorkspaceTemplate(published: true);
        var (_, unpublished) = await SeedWorkspaceTemplate();
        var admin = await Admin();

        var list = await Read<TemplateSummary[]>(await Client(admin).GetAsync("api/templates", Ct));

        Assert.Equal(new[] { published.Id, unpublished.Id }.Order(), list.Select(t => t.Id).Order());
    }

    [Fact]
    public async Task List_with_the_published_filter_shows_an_administrator_only_published_templates()
    {
        var (_, published) = await SeedWorkspaceTemplate(published: true);
        await SeedWorkspaceTemplate();
        var admin = await Admin();

        var list = await Read<TemplateSummary[]>(await Client(admin).GetAsync("api/templates?filter=published", Ct));

        Assert.Equal([published.Id], list.Select(t => t.Id));
    }

    [Fact]
    public async Task List_with_a_parent_id_shows_an_administrator_only_that_parents_children()
    {
        var (_, parent) = await SeedWorkspaceTemplate(published: true);
        var (_, child) = await SeedLinkedTemplate(parent);
        await SeedWorkspaceTemplate();
        var admin = await Admin();

        var list = await Read<TemplateSummary[]>(await Client(admin).GetAsync($"api/templates?pid={parent.Id}", Ct));

        Assert.Equal([child.Id], list.Select(t => t.Id));
    }

    [Fact]
    public async Task List_ignores_a_parent_id_from_a_user()
    {
        var (_, parent) = await SeedWorkspaceTemplate(published: true);
        await SeedLinkedTemplate(parent);
        var user = await Actor().SeedAsync(Ct);

        var list = await Read<TemplateSummary[]>(await Client(user).GetAsync($"api/templates?pid={parent.Id}", Ct));

        Assert.Equal([parent.Id], list.Select(t => t.Id));
    }

    [Fact]
    public async Task List_with_a_term_matches_the_template_name()
    {
        var (_, wanted) = await SeedWorkspaceTemplate(published: true);
        await SeedWorkspaceTemplate(published: true);
        var user = await Actor().SeedAsync(Ct);

        var list = await Read<TemplateSummary[]>(await Client(user).GetAsync($"api/templates?term={wanted.Name}", Ct));

        Assert.Equal([wanted.Id], list.Select(t => t.Id));
    }

    /// <summary>
    /// A worker on one linked copy is shown every other copy of the same parent, with the name of the
    /// workspace holding it, whoever works there.
    /// </summary>
    [Fact]
    public async Task Siblings_include_templates_in_workspaces_the_caller_does_not_work_on()
    {
        var (_, root) = await SeedWorkspaceTemplate(published: true);
        var (mine, linked) = await SeedLinkedTemplate(root);
        var (theirs, sibling) = await SeedLinkedTemplate(root);
        var worker = await Editor(mine);

        var list = await Read<TemplateSummary[]>(await Client(worker).GetAsync($"api/template/{linked.Id}/siblings", Ct));

        Assert.Equal([(sibling.Id, theirs.Name)], list.Select(t => (t.Id, t.WorkspaceName)));
    }

    [Fact]
    public async Task Siblings_of_a_template_with_no_parent_are_empty()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await Editor(workspace);

        var list = await Read<TemplateSummary[]>(await Client(worker).GetAsync($"api/template/{template.Id}/siblings", Ct));

        Assert.Empty(list);
    }

    [Fact]
    public async Task Siblings_with_pub_keep_only_published_ones_and_those_in_the_workspaces_template_scope()
    {
        const string scope = "blue";
        var (_, root) = await SeedWorkspaceTemplate(published: true);
        var workspace = TestData.Workspace(templateScope: scope);
        var linked = TestData.Template(workspace.Id, linked: true, parentId: root.Id);
        var published = TestData.Template(workspace.Id, published: true, parentId: root.Id);
        var scoped = TestData.Template(workspace.Id, audience: scope, parentId: root.Id);
        var hidden = TestData.Template(workspace.Id, parentId: root.Id);
        await Seed(workspace, linked, published, scoped, hidden);
        var worker = await Editor(workspace);

        var list = await Read<TemplateSummary[]>(await Client(worker).GetAsync($"api/template/{linked.Id}/siblings?pub=true", Ct));

        Assert.Equal(new[] { published.Id, scoped.Id }.Order(), list.Select(t => t.Id).Order());
    }

    /// <summary>Load reads the row without its workspace or parent, so their names are null.</summary>
    [Fact]
    public async Task Load_returns_the_template_with_no_workspace_or_parent_name_and_no_detail()
    {
        var (_, root) = await SeedWorkspaceTemplate(published: true);
        var (workspace, linked) = await SeedLinkedTemplate(root);
        var worker = await Editor(workspace);

        var response = await Client(worker).GetAsync($"api/template/{linked.Id}", Ct);

        var loaded = await Read<TemplateModel>(response);
        Assert.Equal(
            (workspace.Id, (string)null, root.Id, (string)null, true),
            (loaded.WorkspaceId, loaded.WorkspaceName, loaded.ParentId, loaded.ParentName, loaded.IsLinked));
        Assert.DoesNotContain("\"detail\"", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Load_of_a_missing_template_is_a_validation_problem()
    {
        var user = await Actor().SeedAsync(Ct);

        var response = await Client(user).GetAsync($"api/template/{TestData.NewId()}", Ct);

        await AssertValidationProblem("id", "ResourceNotFound", response);
    }

    [Fact]
    public async Task Update_stores_the_changed_fields()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await Editor(workspace);

        var response = await Client(worker).PutAsync("api/template", Body(new ChangedTemplate
        {
            Id = template.Id,
            Name = "renamed",
            Description = "new description",
            Networks = "lan wan",
            Iso = $"{workspace.Id}/tools.iso",
            Guestinfo = "key=value",
            IsHidden = true,
            Replicas = 2,
            Variant = 1
        }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var stored = await Stored(template.Id);
        Assert.Equal(
            ("renamed", "new description", "lan wan", $"{workspace.Id}/tools.iso", "key=value", true, 2, 1),
            (stored.Name, stored.Description, stored.Networks, stored.Iso, stored.Guestinfo, stored.IsHidden, stored.Replicas, stored.Variant));
    }

    /// <summary>The body binds to <c>ChangedTemplate</c>, which carries no audience, publication, workspace or detail.</summary>
    [Fact]
    public async Task Update_leaves_the_audience_publication_workspace_and_detail_as_stored()
    {
        var (workspace, template) = await SeedWorkspaceTemplate(audience: "blue");
        var other = TestData.Workspace();
        await Seed(other);
        var worker = await Editor(workspace);

        var response = await Client(worker).PutAsync("api/template", RawJson($$"""
            { "id": "{{template.Id}}", "name": "{{template.Name}}", "audience": "everyone", "isPublished": true,
              "workspaceId": "{{other.Id}}", "detail": "{}" }
            """), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var stored = await Stored(template.Id);
        Assert.Equal(("blue", false, workspace.Id, template.Detail), (stored.Audience, stored.IsPublished, stored.WorkspaceId, stored.Detail));
    }

    /// <summary>A worker may point a template at an ISO path in any workspace's folder; the path is not checked.</summary>
    [Fact]
    public async Task Update_stores_an_iso_path_in_another_workspaces_folder()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var other = TestData.Workspace();
        await Seed(other);
        var worker = await Editor(workspace);

        var response = await Client(worker).PutAsync("api/template", Body(new ChangedTemplate
        {
            Id = template.Id,
            Name = template.Name,
            Iso = $"{other.Id}/private.iso"
        }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal($"{other.Id}/private.iso", (await Stored(template.Id)).Iso);
    }

    [Fact]
    public async Task Update_without_a_name_is_a_validation_problem()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await Editor(workspace);

        var response = await Client(worker).PutAsync("api/template", Body(new ChangedTemplate { Id = template.Id }), Ct);

        await AssertValidationProblem("model", "Missing value for required property 'name'", response);
    }

    /// <summary>A name longer than the 64-character column is answered with a 500.</summary>
    [Fact]
    public async Task Update_answers_a_name_longer_than_the_column_with_a_server_error()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await Editor(workspace);

        var response = await Client(worker).PutAsync("api/template", Body(new ChangedTemplate
        {
            Id = template.Id,
            Name = new string('n', NameLimit + 1)
        }), Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Equal(template.Name, (await Stored(template.Id)).Name);
    }

    [Fact]
    public async Task Delete_of_a_template_with_its_own_disk_removes_its_vms_and_its_disk()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await Editor(workspace);

        var response = await Client(worker).DeleteAsync($"api/template/{template.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal([$"{template.Name}#{workspace.Id}"], Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), workspace.Id).Select(c => c.Args[0]));
        var deleted = (VmTemplate)Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteDisks), workspace.Id)).Args[0];
        Assert.Equal([$"[ds] {workspace.Id}/{template.Name}.vmdk"], deleted.Disks.Select(d => d.Path));
        Assert.Null(await Stored(template.Id));
    }

    [Fact]
    public async Task Delete_of_a_linked_template_removes_its_vms_and_no_disk()
    {
        var (_, root) = await SeedWorkspaceTemplate(published: true);
        var (workspace, linked) = await SeedLinkedTemplate(root);
        var worker = await Editor(workspace);

        var response = await Client(worker).DeleteAsync($"api/template/{linked.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), workspace.Id));
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteDisks), workspace.Id));
        Assert.Null(await Stored(linked.Id));
        Assert.NotNull(await Stored(root.Id));
    }

    [Fact]
    public async Task Delete_of_a_template_others_are_linked_to_is_refused()
    {
        var (workspace, root) = await SeedWorkspaceTemplate(published: true);
        await SeedLinkedTemplate(root);
        var worker = await Editor(workspace);

        await AssertRefused(HttpStatusCode.BadRequest, "TemplateHasDescendents",
            () => Client(worker).DeleteAsync($"api/template/{root.Id}", Ct), workspace.Id, root.Name);
    }

    [Fact]
    public async Task Link_copies_the_sources_settings_into_a_linked_template_named_for_it()
    {
        var target = TestData.Workspace();
        var source = TestData.Template(target.Id, published: true);
        source.Iso = "public/tools.iso";
        source.Guestinfo = "key=value";
        await Seed(target, source);
        var manager = await Actor().WorkerOn(target.Id, Permission.Manager).SeedAsync(Ct);

        var linked = await Read<TemplateModel>(await Client(manager).PostAsync(
            "api/template", Body(new TemplateLink { TemplateId = source.Id, WorkspaceId = target.Id }), Ct));

        var stored = await Stored(linked.Id);
        Assert.Matches($"^{source.Name}-[0-9]{{3}}$", stored.Name);
        Assert.Equal(
            (true, source.Id, target.Id, source.Description, "public/tools.iso", source.Networks, "key=value", (string)null, false),
            (stored.IsLinked, stored.ParentId, stored.WorkspaceId, stored.Description, stored.Iso, stored.Networks, stored.Guestinfo, stored.Detail, stored.IsPublished));
    }

    [Fact]
    public async Task Link_by_a_user_into_a_workspace_at_its_template_limit_is_refused()
    {
        var (_, source) = await SeedWorkspaceTemplate(published: true);
        var target = TestData.Workspace();
        await Seed(target, TestData.Template(target.Id), TestData.Template(target.Id), TestData.Template(target.Id));
        var manager = await Actor().WorkerOn(target.Id, Permission.Manager).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.BadRequest, "TemplateLimitReached", () => Client(manager).PostAsync(
            "api/template", Body(new TemplateLink { TemplateId = source.Id, WorkspaceId = target.Id }), Ct), target.Id);
    }

    [Fact]
    public async Task Link_by_a_creator_into_a_workspace_at_its_template_limit_is_allowed()
    {
        var (_, source) = await SeedWorkspaceTemplate(published: true);
        var target = TestData.Workspace();
        await Seed(target, TestData.Template(target.Id), TestData.Template(target.Id), TestData.Template(target.Id));
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(target.Id, Permission.Manager).SeedAsync(Ct);

        var response = await Client(creator).PostAsync(
            "api/template", Body(new TemplateLink { TemplateId = source.Id, WorkspaceId = target.Id }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(4, await ReadBack(db => db.Templates.CountAsync(t => t.WorkspaceId == target.Id, Ct)));
    }

    [Fact]
    public async Task Link_into_a_missing_workspace_is_a_validation_problem()
    {
        var (_, source) = await SeedWorkspaceTemplate(published: true);
        var user = await Actor().SeedAsync(Ct);

        var response = await Client(user).PostAsync(
            "api/template", Body(new TemplateLink { TemplateId = source.Id, WorkspaceId = TestData.NewId() }), Ct);

        await AssertValidationProblem("model", "ResourceNotFound", response);
    }

    /// <summary>A source named close to the 64-character column gets a suffix that overflows it: a 500.</summary>
    [Fact]
    public async Task Link_answers_a_source_name_of_the_full_column_width_with_a_server_error()
    {
        var target = TestData.Workspace();
        var source = TestData.Template(target.Id, name: new string('s', NameLimit), published: true);
        await Seed(target, source);
        var manager = await Actor().WorkerOn(target.Id, Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).PostAsync(
            "api/template", Body(new TemplateLink { TemplateId = source.Id, WorkspaceId = target.Id }), Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Equal(1, await ReadBack(db => db.Templates.CountAsync(t => t.WorkspaceId == target.Id, Ct)));
    }

    [Fact]
    public async Task Unlink_copies_the_parents_detail_with_its_disks_moved_into_the_workspace()
    {
        var (parentWorkspace, root) = await SeedWorkspaceTemplate(published: true);
        var (workspace, linked) = await SeedLinkedTemplate(root);
        var worker = await Editor(workspace);

        var response = await Client(worker).PostAsync(
            "api/template/unlink", Body(new TemplateLink { TemplateId = linked.Id, WorkspaceId = workspace.Id }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var detail = await StoredDetail(linked.Id);
        Assert.Equal(
            (linked.Name, $"[ds] {workspace.Id}/{linked.Id}_0.vmdk", $"[ds] {parentWorkspace.Id}/{root.Name}.vmdk"),
            (detail.Name, detail.Disks.Single().Path, detail.Disks.Single().Source));
        Assert.False((await Stored(linked.Id)).IsLinked);
        Assert.Empty(Hypervisor.CallsMentioning(workspace.Id));
    }

    [Fact]
    public async Task Unlink_of_a_template_that_is_not_linked_changes_nothing()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await Editor(workspace);
        string before = await DatabaseDigest();

        var response = await Client(worker).PostAsync(
            "api/template/unlink", Body(new TemplateLink { TemplateId = template.Id, WorkspaceId = workspace.Id }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(before, await DatabaseDigest());
    }

    [Fact]
    public async Task Relink_to_a_template_with_another_parent_is_refused()
    {
        var (_, root) = await SeedWorkspaceTemplate(published: true);
        var (_, otherRoot) = await SeedWorkspaceTemplate(published: true);
        var (workspace, linked) = await SeedLinkedTemplate(root);
        var stranger = TestData.Template(workspace.Id, linked: true, parentId: otherRoot.Id);
        await Seed(stranger);
        var worker = await Editor(workspace);

        await AssertRefused(HttpStatusCode.BadRequest, "TemplateNotPublished", () => Client(worker).PostAsync(
            "api/template/relink",
            Body(new TemplateReLink { TemplateId = linked.Id, ParentId = stranger.Id, WorkspaceId = workspace.Id }), Ct));
    }

    [Fact]
    public async Task Relink_naming_another_workspace_is_a_validation_problem()
    {
        var (_, root) = await SeedWorkspaceTemplate(published: true);
        var (workspace, linked) = await SeedLinkedTemplate(root);
        var (other, sibling) = await SeedLinkedTemplate(root);
        var worker = await Editor(workspace);

        var response = await Client(worker).PostAsync(
            "api/template/relink",
            Body(new TemplateReLink { TemplateId = linked.Id, ParentId = sibling.Id, WorkspaceId = other.Id }), Ct);

        await AssertValidationProblem("model", "ResourceNotFound", response);
    }

    [Fact]
    public async Task Detail_load_returns_the_detail_and_the_parent()
    {
        var (_, root) = await SeedWorkspaceTemplate(published: true);
        var (_, linked) = await SeedLinkedTemplate(root);
        var admin = await Admin();

        var detail = await Read<TemplateDetail>(await Client(admin).GetAsync($"api/template-detail/{linked.Id}", Ct));

        Assert.Equal((linked.Id, (string)null, root.Id, root.Detail), (detail.Id, detail.Detail, detail.Parent.Id, detail.Parent.Detail));
    }

    [Fact]
    public async Task Detail_create_stores_a_template_in_no_workspace_with_a_placeholder_disk_named_for_it()
    {
        var admin = await Admin();

        var created = await Read<TemplateDetail>(await Client(admin).PostAsync(
            "api/template-detail", Body(new NewTemplateDetail { Name = "Kali Linux 2026" }), Ct));

        var stored = await Stored(created.Id);
        Assert.Equal(((string)null, "Kali Linux 2026"), (stored.WorkspaceId, stored.Name));
        Assert.Equal([$"[ds] {Placeholder}/kali-linux-2026.vmdk"], (await StoredDetail(created.Id)).Disks.Select(d => d.Path));
    }

    [Fact]
    public async Task Detail_create_with_an_id_in_use_is_a_validation_problem()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Admin();

        var response = await Client(admin).PostAsync(
            "api/template-detail", Body(new NewTemplateDetail { Id = template.Id, Name = "copy" }), Ct);

        await AssertValidationProblem("model", "ResourceAlreadyExists", response);
    }

    [Fact]
    public async Task Detail_create_with_a_detail_that_is_not_a_template_is_refused()
    {
        var admin = await Admin();

        var response = await AssertRefused(HttpStatusCode.BadRequest, null, () => Client(admin).PostAsync(
            "api/template-detail", Body(new NewTemplateDetail { Name = "bad", Detail = "not json" }), Ct));

        Assert.StartsWith("{\"message\":\"Argument Detail is not a valid template: ", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Detail_configure_stores_the_audience_publication_and_detail()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var admin = await Admin();
        string detail = TestData.VSphereDetail(workspace.Id, "other");

        var response = await Client(admin).PutAsync("api/template-detail", Body(new ChangedTemplateDetail
        {
            Id = template.Id,
            Name = "configured",
            Audience = "blue",
            IsPublished = true,
            Detail = detail
        }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var stored = await Stored(template.Id);
        Assert.Equal(("configured", "blue", true, detail), (stored.Name, stored.Audience, stored.IsPublished, stored.Detail));
    }

    [Fact]
    public async Task Detail_configure_with_a_firmware_other_than_bios_or_efi_is_refused()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Admin();

        await AssertRefused(HttpStatusCode.BadRequest, "Argument Firmware must be 'bios' or 'efi'. (Parameter 'detail')",
            () => Client(admin).PutAsync("api/template-detail", Body(new ChangedTemplateDetail
            {
                Id = template.Id,
                Name = template.Name,
                Detail = """{ "name": "vm", "firmware": "uefi", "disks": [] }"""
            }), Ct));
    }

    [Fact]
    public async Task Clone_names_the_copy_with_a_clone_suffix_and_moves_its_disks_into_its_own_files()
    {
        var (workspace, template) = await SeedWorkspaceTemplate(published: true);
        var admin = await Admin();

        var clone = await Read<TemplateDetail>(await Client(admin).PostAsync(
            "api/template/clone", Body(new TemplateClone { Id = template.Id }), Ct));

        var stored = await Stored(clone.Id);
        Assert.Equal(
            ($"{template.Name}-CLONE", template.Id, workspace.Id, false, false),
            (stored.Name, stored.ParentId, stored.WorkspaceId, stored.IsPublished, stored.IsLinked));
        Assert.Equal([$"[ds] {workspace.Id}/{clone.Id}_0.vmdk"], (await StoredDetail(clone.Id)).Disks.Select(d => d.Path));
    }

    [Fact]
    public async Task Clone_of_a_versioned_name_takes_the_next_version()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id, name: "kali-v2");
        await Seed(workspace, template);
        var admin = await Admin();

        var clone = await Read<TemplateDetail>(await Client(admin).PostAsync(
            "api/template/clone", Body(new TemplateClone { Id = template.Id }), Ct));

        Assert.Equal("kali-v3", (await Stored(clone.Id)).Name);
    }

    [Fact]
    public async Task Clone_with_a_name_uses_it()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Admin();

        var clone = await Read<TemplateDetail>(await Client(admin).PostAsync(
            "api/template/clone", Body(new TemplateClone { Id = template.Id, Name = "chosen" }), Ct));

        Assert.Equal("chosen", (await Stored(clone.Id)).Name);
    }

    /// <summary>A source named close to the 64-character column gets a suffix that overflows it: a 500.</summary>
    [Fact]
    public async Task Clone_answers_a_source_name_of_the_full_column_width_with_a_server_error()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id, name: new string('c', NameLimit));
        await Seed(workspace, template);
        var admin = await Admin();

        var response = await Client(admin).PostAsync("api/template/clone", Body(new TemplateClone { Id = template.Id }), Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Equal(1, await ReadBack(db => db.Templates.CountAsync(t => t.WorkspaceId == workspace.Id, Ct)));
    }

    /// <summary>A linked template, which has no detail, is reported as a placeholder disk with no name.</summary>
    [Fact]
    public async Task Disk_report_lists_each_disk_path_once_and_a_nameless_placeholder_for_a_linked_template()
    {
        var workspace = TestData.Workspace();
        var first = TestData.Template(workspace.Id, name: "a", detail: TestData.VSphereDetail(workspace.Id, "shared"));
        var second = TestData.Template(workspace.Id, name: "b", detail: TestData.VSphereDetail(workspace.Id, "shared"));
        var linked = TestData.Template(workspace.Id, linked: true, parentId: first.Id);
        await Seed(workspace, first, second, linked);
        var admin = await Admin();

        var report = await Read<string[]>(await Client(admin).GetAsync("api/report/disks", Ct));

        Assert.Equal([$"{Placeholder}/.vmdk", $"{workspace.Id}/shared.vmdk"], report);
    }

    [Fact]
    public async Task Health_check_of_a_template_whose_vm_is_deployed_is_a_bad_request()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        Hypervisor.AddVm(template.Name, workspace.Id);

        var response = await Client().GetAsync($"api/healthz/{template.Id}", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
    }

    [Fact]
    public async Task Health_check_of_a_missing_template_is_a_validation_problem()
    {
        var response = await Client().GetAsync($"api/healthz/{TestData.NewId()}", Ct);

        await AssertValidationProblem("id", "ResourceNotFound", response);
    }

    /// <summary>vSphere splits guest settings on semicolons and line breaks, and prefixes each key with <c>guestinfo.</c>.</summary>
    [Fact]
    public async Task Health_check_sends_the_guest_settings_split_on_semicolons_and_line_breaks()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id);
        template.Guestinfo = "a=1;b=2\nguestinfo.c=3";
        await Seed(workspace, template);

        await Client().GetAsync($"api/healthz/{template.Id}", Ct);

        var sent = (VmTemplate)Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.Refresh), workspace.Id)).Args[0];
        Assert.Equal(
            [("guestinfo.a", "1"), ("guestinfo.b", "2"), ("guestinfo.c", "3")],
            sent.GuestSettings.Select(g => (g.Key, g.Value)));
    }
}
