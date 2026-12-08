// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;
using TemplateModel = TopoMojo.Api.Models.Template;

namespace TopoMojo.Api.Tests.Features.Templates;

/// <summary>
/// Who may call each <c>TemplateController</c> route. A template's own gate (<c>TemplateService.CanEdit</c>)
/// admits any worker row on the template's workspace, whatever its permission, so the allowed caller holds
/// <c>Permission.None</c> there and the near miss is a workspace manager somewhere else.
/// </summary>
public class TemplateControllerGateTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    /// <summary>A scope token no seeded template or workspace carries.</summary>
    private const string OtherScope = "red";

    /// <summary>The audience token the audience-gated templates carry.</summary>
    private const string TemplateAudience = "blue";

    private Task<TestActor> WorkerWithNoPermissionOn(Data.Workspace workspace) =>
        Actor().WorkerOn(workspace.Id, Permission.None).SeedAsync(Ct);

    private async Task<TestActor> ManagerOfAnotherWorkspace()
    {
        var other = TestData.Workspace();
        await Seed(other);

        return await Actor().WorkerOn(other.Id, Permission.Manager).SeedAsync(Ct);
    }

    private static ChangedTemplate Change(Data.Template template) => new()
    {
        Id = template.Id,
        Name = template.Name + "-changed",
        Description = "changed",
        Networks = template.Networks
    };

    [Fact]
    public async Task Siblings_are_listed_for_a_worker_holding_no_permission_on_the_templates_workspace()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await WorkerWithNoPermissionOn(workspace);

        var response = await Client(worker).GetAsync($"api/template/{template.Id}/siblings", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Siblings_are_forbidden_to_a_manager_of_another_workspace()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var manager = await ManagerOfAnotherWorkspace();

        await AssertForbidden(() => Client(manager).GetAsync($"api/template/{template.Id}/siblings", Ct), template.Id);
    }

    [Fact]
    public async Task Load_is_allowed_to_a_worker_holding_no_permission_on_the_templates_workspace()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await WorkerWithNoPermissionOn(workspace);

        var loaded = await Read<TemplateModel>(await Client(worker).GetAsync($"api/template/{template.Id}", Ct));

        Assert.Equal(template.Id, loaded.Id);
    }

    [Fact]
    public async Task Load_is_forbidden_to_a_manager_of_another_workspace()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var manager = await ManagerOfAnotherWorkspace();

        await AssertForbidden(() => Client(manager).GetAsync($"api/template/{template.Id}", Ct), template.Id);
    }

    /// <summary><c>AuthorizeAny</c> admits an administrator before it reads any membership.</summary>
    [Fact]
    public async Task Load_is_allowed_to_an_administrator_who_works_on_no_workspace()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var loaded = await Read<TemplateModel>(await Client(admin).GetAsync($"api/template/{template.Id}", Ct));

        Assert.Equal(template.Id, loaded.Id);
    }

    [Fact]
    public async Task Load_is_forbidden_to_a_creator_who_works_on_no_workspace()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).GetAsync($"api/template/{template.Id}", Ct), template.Id);
    }

    [Fact]
    public async Task Update_is_allowed_to_a_worker_holding_no_permission_on_the_templates_workspace()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await WorkerWithNoPermissionOn(workspace);

        var response = await Client(worker).PutAsync("api/template", Body(Change(template)), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(template.Name + "-changed", await ReadBack(db => db.Templates.Where(t => t.Id == template.Id).Select(t => t.Name).SingleAsync(Ct)));
    }

    [Fact]
    public async Task Update_is_forbidden_to_a_manager_of_another_workspace()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var manager = await ManagerOfAnotherWorkspace();

        await AssertForbidden(() => Client(manager).PutAsync("api/template", Body(Change(template)), Ct), template.Id);
    }

    [Fact]
    public async Task Delete_is_allowed_to_a_worker_holding_no_permission_on_the_templates_workspace()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var worker = await WorkerWithNoPermissionOn(workspace);

        var response = await Client(worker).DeleteAsync($"api/template/{template.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.False(await ReadBack(db => db.Templates.AnyAsync(t => t.Id == template.Id, Ct)));
    }

    [Fact]
    public async Task Delete_is_forbidden_to_a_manager_of_another_workspace()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var manager = await ManagerOfAnotherWorkspace();

        await AssertForbidden(() => Client(manager).DeleteAsync($"api/template/{template.Id}", Ct), workspace.Id, template.Name);
    }

    /// <summary>A template outside any workspace has no workers, so only an administrator passes its gate.</summary>
    [Fact]
    public async Task Delete_of_a_template_in_no_workspace_is_forbidden_to_a_creator()
    {
        var template = TestData.Template(workspaceId: null);
        await Seed(template);
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).DeleteAsync($"api/template/{template.Id}", Ct), template.Name);
    }

    /// <summary>
    /// The link gate reads the template's audience only. The caller works on no workspace, yet links a
    /// published template into a workspace of someone else's.
    /// </summary>
    [Fact]
    public async Task Link_of_a_published_template_is_allowed_into_a_workspace_the_caller_does_not_work_on()
    {
        var (_, source) = await SeedWorkspaceTemplate(published: true);
        var target = TestData.Workspace();
        await Seed(target);
        var stranger = await Actor().SeedAsync(Ct);

        var linked = await Read<TemplateModel>(await Client(stranger).PostAsync(
            "api/template", Body(new TemplateLink { TemplateId = source.Id, WorkspaceId = target.Id }), Ct));

        Assert.Equal((target.Id, source.Id, true), (linked.WorkspaceId, linked.ParentId, linked.IsLinked));
        Assert.True(await ReadBack(db => db.Templates.AnyAsync(t => t.WorkspaceId == target.Id && t.ParentId == source.Id, Ct)));
    }

    [Fact]
    public async Task Link_of_an_unpublished_template_is_allowed_by_an_audience_the_caller_holds()
    {
        var (_, source) = await SeedWorkspaceTemplate(audience: TemplateAudience);
        var target = TestData.Workspace();
        await Seed(target);
        var manager = await Actor().WithScope(TemplateAudience).WorkerOn(target.Id, Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).PostAsync(
            "api/template", Body(new TemplateLink { TemplateId = source.Id, WorkspaceId = target.Id }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Link_of_an_unpublished_template_is_allowed_by_the_target_workspaces_template_scope()
    {
        var (_, source) = await SeedWorkspaceTemplate(audience: TemplateAudience);
        var target = TestData.Workspace(templateScope: TemplateAudience);
        await Seed(target);
        var manager = await Actor().WorkerOn(target.Id, Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).PostAsync(
            "api/template", Body(new TemplateLink { TemplateId = source.Id, WorkspaceId = target.Id }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Link_of_an_unpublished_template_is_forbidden_to_a_manager_of_the_target_without_its_audience()
    {
        var (_, source) = await SeedWorkspaceTemplate(audience: TemplateAudience);
        var target = TestData.Workspace(templateScope: OtherScope);
        await Seed(target);
        var manager = await Actor().WithScope(OtherScope).WorkerOn(target.Id, Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(manager).PostAsync(
            "api/template", Body(new TemplateLink { TemplateId = source.Id, WorkspaceId = target.Id }), Ct),
            source.Id, target.Id);
    }

    [Fact]
    public async Task Unlink_is_allowed_to_a_worker_holding_no_permission_on_the_templates_workspace()
    {
        var (_, parent) = await SeedWorkspaceTemplate(published: true);
        var (workspace, linked) = await SeedLinkedTemplate(parent);
        var worker = await WorkerWithNoPermissionOn(workspace);

        var unlinked = await Read<TemplateModel>(await Client(worker).PostAsync(
            "api/template/unlink", Body(new TemplateLink { TemplateId = linked.Id, WorkspaceId = workspace.Id }), Ct));

        Assert.False(unlinked.IsLinked);
    }

    [Fact]
    public async Task Unlink_is_forbidden_to_a_manager_of_another_workspace()
    {
        var (_, parent) = await SeedWorkspaceTemplate(published: true);
        var (workspace, linked) = await SeedLinkedTemplate(parent);
        var manager = await ManagerOfAnotherWorkspace();

        await AssertForbidden(() => Client(manager).PostAsync(
            "api/template/unlink", Body(new TemplateLink { TemplateId = linked.Id, WorkspaceId = workspace.Id }), Ct),
            linked.Id, workspace.Id);
    }

    [Fact]
    public async Task Relink_is_allowed_to_a_worker_holding_no_permission_on_the_templates_workspace()
    {
        var (_, root) = await SeedWorkspaceTemplate(published: true);
        var (workspace, linked) = await SeedLinkedTemplate(root);
        var sibling = TestData.Template(workspace.Id, linked: true, parentId: root.Id);
        await Seed(sibling);
        var worker = await WorkerWithNoPermissionOn(workspace);

        var relinked = await Read<TemplateModel>(await Client(worker).PostAsync(
            "api/template/relink",
            Body(new TemplateReLink { TemplateId = linked.Id, ParentId = sibling.Id, WorkspaceId = workspace.Id }), Ct));

        Assert.Equal(sibling.Id, relinked.ParentId);
    }

    [Fact]
    public async Task Relink_is_forbidden_to_a_manager_of_another_workspace()
    {
        var (_, root) = await SeedWorkspaceTemplate(published: true);
        var (workspace, linked) = await SeedLinkedTemplate(root);
        var sibling = TestData.Template(workspace.Id, linked: true, parentId: root.Id);
        await Seed(sibling);
        var manager = await ManagerOfAnotherWorkspace();

        await AssertForbidden(() => Client(manager).PostAsync(
            "api/template/relink",
            Body(new TemplateReLink { TemplateId = linked.Id, ParentId = sibling.Id, WorkspaceId = workspace.Id }), Ct),
            linked.Id);
    }

    [Fact]
    public async Task Detail_load_is_allowed_to_an_administrator()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var detail = await Read<TemplateDetail>(await Client(admin).GetAsync($"api/template-detail/{template.Id}", Ct));

        Assert.Equal(template.Detail, detail.Detail);
    }

    [Fact]
    public async Task Detail_load_is_forbidden_to_a_creator_who_works_on_the_templates_workspace()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(workspace.Id, Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).GetAsync($"api/template-detail/{template.Id}", Ct), template.Id);
    }

    [Fact]
    public async Task Detail_create_is_allowed_to_an_administrator()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string name = $"new{TestData.Short()}";

        var response = await Client(admin).PostAsync("api/template-detail", Body(new NewTemplateDetail { Name = name }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.True(await ReadBack(db => db.Templates.AnyAsync(t => t.Name == name, Ct)));
    }

    [Fact]
    public async Task Detail_create_is_forbidden_to_a_creator()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).PostAsync(
            "api/template-detail", Body(new NewTemplateDetail { Name = $"new{TestData.Short()}" }), Ct));
    }

    [Fact]
    public async Task Clone_is_allowed_to_an_administrator()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var clone = await Read<TemplateDetail>(await Client(admin).PostAsync(
            "api/template/clone", Body(new TemplateClone { Id = template.Id }), Ct));

        Assert.True(await ReadBack(db => db.Templates.AnyAsync(t => t.Id == clone.Id && t.ParentId == template.Id, Ct)));
    }

    [Fact]
    public async Task Clone_is_forbidden_to_a_creator_who_works_on_the_templates_workspace()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(workspace.Id, Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).PostAsync(
            "api/template/clone", Body(new TemplateClone { Id = template.Id }), Ct), template.Id);
    }

    [Fact]
    public async Task Detail_configure_is_allowed_to_an_administrator()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var response = await Client(admin).PutAsync("api/template-detail", Body(new ChangedTemplateDetail
        {
            Id = template.Id,
            Name = template.Name,
            Detail = template.Detail,
            IsPublished = true
        }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.True(await ReadBack(db => db.Templates.Where(t => t.Id == template.Id).Select(t => t.IsPublished).SingleAsync(Ct)));
    }

    [Fact]
    public async Task Detail_configure_is_forbidden_to_a_creator_who_works_on_the_templates_workspace()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();
        var creator = await Actor().WithRole(UserRole.Creator).WorkerOn(workspace.Id, Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).PutAsync("api/template-detail", Body(new ChangedTemplateDetail
        {
            Id = template.Id,
            Name = template.Name,
            Detail = template.Detail,
            IsPublished = true
        }), Ct), template.Id);
    }

    [Fact]
    public async Task Disk_report_is_allowed_to_an_administrator()
    {
        await SeedWorkspaceTemplate();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var response = await Client(admin).GetAsync("api/report/disks", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Disk_report_is_forbidden_to_a_creator()
    {
        await SeedWorkspaceTemplate();
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).GetAsync("api/report/disks", Ct));
    }

    /// <summary>The health check is anonymous: it answers a caller with no identity and asks the hypervisor.</summary>
    [Fact]
    public async Task Health_check_is_answered_for_an_anonymous_caller()
    {
        var (workspace, template) = await SeedWorkspaceTemplate();

        var response = await Client().GetAsync($"api/healthz/{template.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.Refresh), workspace.Id));
    }
}
