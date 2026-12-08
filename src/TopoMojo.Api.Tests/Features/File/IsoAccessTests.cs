// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Controllers;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;
using IoFile = System.IO.File;

namespace TopoMojo.Api.Tests.Features.Files;

/// <summary>
/// <c>GET api/workspace/{workspaceId}/iso-usage</c> and <c>DELETE api/workspace/{workspaceId}/iso</c>,
/// both behind <c>FileController.AuthorizeIsoAccess</c>: the path is <c>{workspaceId}/{file}</c> or a bare
/// file name, the workspace id must parse as a Guid, a workspace's ISOs take an Editor (or an
/// Administrator), and the public area (the empty Guid) takes an Administrator.
/// </summary>
public class IsoAccessTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string IsoFile = "tools.iso";

    private string IsoPath(string key, string file) => Path.Combine(Factory.IsoRoot, key, file);

    private async Task<Data.Workspace> SeedWorkspace()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        return workspace;
    }

    private string WriteIso(string key, string file = IsoFile)
    {
        string path = IsoPath(key, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        IoFile.WriteAllText(path, "iso");
        return path;
    }

    private static string UniqueIso() => $"public-{TestData.Short()}.iso";

    // F8: iso-usage

    [Fact]
    public async Task Iso_usage_lists_the_templates_and_active_gamespaces_using_the_iso_for_an_editor()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id);
        template.Iso = $"{workspace.Id}/{IsoFile}";
        var active = TestData.Gamespace(workspace, TestData.NewId());
        var ended = TestData.Gamespace(workspace, TestData.NewId(), ended: true);
        await Seed(workspace, template, active, ended);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        var report = await Read<IsoUsageReport>(await Client(editor).GetAsync(
            $"api/workspace/{workspace.Id}/iso-usage?path={workspace.Id}/{IsoFile}", Ct));

        Assert.Equal([(template.Id, template.Name, workspace.Name)], report.Templates.Select(t => (t.Id, t.Name, t.WorkspaceName)));
        Assert.Equal([active.Id], report.ActiveGamespaces.Select(g => g.Id));
    }

    [Fact]
    public async Task Iso_usage_is_forbidden_to_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        await AssertForbidden(() => Client(viewer).GetAsync(
            $"api/workspace/{workspace.Id}/iso-usage?path={workspace.Id}/{IsoFile}", Ct), workspace.Id);
    }

    [Fact]
    public async Task Iso_usage_is_forbidden_to_an_editor_of_another_workspace()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        var editor = await Actor().WorkerOn(other.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertForbidden(() => Client(editor).GetAsync(
            $"api/workspace/{workspace.Id}/iso-usage?path={workspace.Id}/{IsoFile}", Ct), workspace.Id);
    }

    [Fact]
    public async Task Iso_usage_of_a_public_iso_is_forbidden_to_a_creator()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).GetAsync(
            $"api/workspace/{PublicIsoKey}/iso-usage?path={PublicIsoKey}/{IsoFile}", Ct), PublicIsoKey);
    }

    [Fact]
    public async Task Iso_usage_of_a_public_iso_is_allowed_to_an_administrator()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var report = await Read<IsoUsageReport>(await Client(admin).GetAsync(
            $"api/workspace/{PublicIsoKey}/iso-usage?path={PublicIsoKey}/{UniqueIso()}", Ct));

        Assert.Empty(report.Templates);
    }

    [Fact]
    public async Task Iso_usage_without_a_path_is_a_bad_request()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).GetAsync($"api/workspace/{workspace.Id}/iso-usage", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Equal("ISO path is required", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Iso_usage_of_a_path_in_another_workspace_is_a_bad_request()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).GetAsync($"api/workspace/{workspace.Id}/iso-usage?path={other.Id}/{IsoFile}", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Equal("Path workspace ID does not match route", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Iso_usage_of_a_nested_path_is_a_bad_request()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).GetAsync($"api/workspace/{workspace.Id}/iso-usage?path={workspace.Id}/sub/{IsoFile}", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Equal("Invalid ISO path format", await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>A workspace id carrying a <c>Core:Tenant</c> prefix is refused as a malformed id.</summary>
    [Fact]
    public async Task Iso_usage_refuses_a_tenant_prefixed_workspace_id_as_malformed()
    {
        var workspace = TestData.Workspace();
        workspace.Id = "tm" + workspace.Id[2..];
        await Seed(workspace);
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).GetAsync($"api/workspace/{workspace.Id}/iso-usage?path={workspace.Id}/{IsoFile}", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Equal("Invalid workspace ID format", await response.Content.ReadAsStringAsync(Ct));
    }

    // F9: iso delete

    [Fact]
    public async Task Iso_delete_removes_the_workspace_iso_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        string path = WriteIso(workspace.Id);
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        var response = await Client(editor).DeleteAsync($"api/workspace/{workspace.Id}/iso?path={workspace.Id}/{IsoFile}", Ct);

        Assert.True(await Read<bool>(response));
        Assert.False(IoFile.Exists(path));
    }

    [Fact]
    public async Task Iso_delete_takes_a_bare_file_name_for_the_routed_workspace()
    {
        var workspace = await SeedWorkspace();
        string path = WriteIso(workspace.Id);
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).DeleteAsync($"api/workspace/{workspace.Id}/iso?path={IsoFile}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.False(IoFile.Exists(path));
    }

    [Fact]
    public async Task Iso_delete_is_forbidden_to_a_worker_without_edit_and_keeps_the_file()
    {
        var workspace = await SeedWorkspace();
        string path = WriteIso(workspace.Id);
        var viewer = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        await AssertForbidden(() => Client(viewer).DeleteAsync($"api/workspace/{workspace.Id}/iso?path={workspace.Id}/{IsoFile}", Ct), workspace.Id);

        Assert.True(IoFile.Exists(path));
    }

    [Fact]
    public async Task Iso_delete_is_forbidden_to_an_editor_of_another_workspace_and_keeps_the_file()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        string path = WriteIso(workspace.Id);
        var editor = await Actor().WorkerOn(other.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertForbidden(() => Client(editor).DeleteAsync($"api/workspace/{workspace.Id}/iso?path={workspace.Id}/{IsoFile}", Ct), workspace.Id);

        Assert.True(IoFile.Exists(path));
    }

    [Fact]
    public async Task Iso_delete_of_a_public_iso_is_forbidden_to_a_creator_and_keeps_the_file()
    {
        string file = UniqueIso();
        string path = WriteIso(PublicIsoKey, file);
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).DeleteAsync($"api/workspace/{PublicIsoKey}/iso?path={PublicIsoKey}/{file}", Ct), file);

        Assert.True(IoFile.Exists(path));
    }

    [Fact]
    public async Task Iso_delete_of_a_public_iso_is_allowed_to_an_administrator()
    {
        string file = UniqueIso();
        string path = WriteIso(PublicIsoKey, file);
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var response = await Client(admin).DeleteAsync($"api/workspace/{PublicIsoKey}/iso?path={PublicIsoKey}/{file}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.False(IoFile.Exists(path));
    }

    [Fact]
    public async Task Iso_delete_of_a_missing_file_is_not_found()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).DeleteAsync($"api/workspace/{workspace.Id}/iso?path={workspace.Id}/{IsoFile}", Ct);

        await AssertStatus(HttpStatusCode.NotFound, response);
        Assert.Equal($"ISO file not found: {workspace.Id}/{IsoFile}", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Iso_delete_of_a_path_in_another_workspace_is_a_bad_request_and_keeps_its_file()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        string path = WriteIso(other.Id);
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).DeleteAsync($"api/workspace/{workspace.Id}/iso?path={other.Id}/{IsoFile}", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.True(IoFile.Exists(path));
    }

    [Fact]
    public async Task Iso_delete_of_a_route_id_that_is_not_a_guid_is_a_bad_request()
    {
        var editor = await Actor().SeedAsync(Ct);

        var response = await Client(editor).DeleteAsync($"api/workspace/not-a-guid/iso?path={IsoFile}", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Equal("Invalid workspace ID format", await response.Content.ReadAsStringAsync(Ct));
    }
}
