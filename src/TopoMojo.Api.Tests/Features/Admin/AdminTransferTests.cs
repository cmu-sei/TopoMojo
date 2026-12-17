// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Admin;

/// <summary>
/// Moving workspaces between TopoMojo instances: <c>api/admin/download</c> and <c>api/admin/upload</c>
/// carry an archive over HTTP; <c>api/admin/export</c> and <c>api/admin/import</c> leave it in, and read it
/// from, the topo root.
/// </summary>
public class AdminTransferTests(DatabaseFixture fixture, AdminIsolatedFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AdminIsolatedFactory>
{
    private const string DataEntry = "_data.json";
    private const string DisksEntry = "_disks.txt";

    [Fact]
    public async Task Download_archives_the_workspace_its_disks_and_its_document()
    {
        var (admin, workspace, template) = await SeedWorkspaceWithTemplate();
        WriteDocument(workspace.Id, "# notes");

        var response = await Client(admin).PostAsync("api/admin/download", Body(new[] { workspace.Id }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        using var zip = new ZipArchive(await response.Content.ReadAsStreamAsync(Ct));
        Assert.Equal([DataEntry, DisksEntry, $"{workspace.Id}.md"], zip.Entries.Select(e => e.FullName).Order());
        Assert.Contains(Disk(template), await EntryText(zip, DisksEntry));
        Assert.Equal("# notes", await EntryText(zip, $"{workspace.Id}.md"));
    }

    /// <summary>The archive carries the workspace without its workers, gamespaces or share code.</summary>
    [Fact]
    public async Task Download_leaves_out_the_workers_and_the_share_code()
    {
        var (admin, workspace, template) = await SeedWorkspaceWithTemplate();

        var response = await Client(admin).PostAsync("api/admin/download", Body(new[] { workspace.Id }), Ct);

        var data = await ArchivedWorkspaces(response);
        var archived = data.Single(w => w.GetProperty("Id").GetString() == workspace.Id);
        Assert.Equal(
            (0, "", template.Id),
            (archived.GetProperty("Workers").GetArrayLength(),
             archived.GetProperty("ShareCode").GetString(),
             archived.GetProperty("Templates")[0].GetProperty("Id").GetString()));
    }

    [Fact]
    public async Task Download_of_all_archives_every_workspace()
    {
        var (admin, first, _) = await SeedWorkspaceWithTemplate();
        var second = TestData.Workspace();
        await Seed(second);

        var response = await Client(admin).PostAsync("api/admin/download", Body(new[] { "all" }), Ct);

        var ids = (await ArchivedWorkspaces(response)).Select(w => w.GetProperty("Id").GetString()).ToArray();
        Assert.Contains(first.Id, ids);
        Assert.Contains(second.Id, ids);
    }

    [Fact]
    public async Task Upload_imports_the_workspaces_of_an_archive_with_their_templates_and_document()
    {
        var (admin, workspace, template) = await SeedWorkspaceWithTemplate();
        WriteDocument(workspace.Id, "# notes");
        byte[] archive = await DownloadArchive(admin, workspace.Id);
        await RemoveWorkspace(workspace.Id);

        var response = await Client(admin).PostAsync("api/admin/upload", Archive(archive), Ct);

        Assert.Contains($"Success: {workspace.Name} {workspace.Id}", await Read<string[]>(response));
        Assert.Equal(template.Id, await ReadBack(db => db.Templates.Where(t => t.WorkspaceId == workspace.Id).Select(t => t.Id).SingleAsync(Ct)));
        Assert.Equal("# notes", File.ReadAllText(DocumentPath(workspace.Id)));
    }

    [Fact]
    public async Task Upload_reports_a_workspace_already_here_as_a_duplicate_and_changes_nothing()
    {
        var (admin, workspace, _) = await SeedWorkspaceWithTemplate();
        byte[] archive = await DownloadArchive(admin, workspace.Id);
        string before = await DatabaseDigest();

        var response = await Client(admin).PostAsync("api/admin/upload", Archive(archive), Ct);

        Assert.Contains($"Duplicate: {workspace.Name} {workspace.Id}", await Read<string[]>(response));
        Assert.Equal(before, await DatabaseDigest());
    }

    [Fact]
    public async Task Import_imports_each_archive_at_the_top_of_the_topo_root_and_marks_it_imported()
    {
        var (admin, workspace, _) = await SeedWorkspaceWithTemplate();
        byte[] archive = await DownloadArchive(admin, workspace.Id);
        await RemoveWorkspace(workspace.Id);
        string path = Path.Combine(factory.TopoRoot, $"{TestData.NewId()}_export.zip");
        File.WriteAllBytes(path, archive);

        var response = await Client(admin).GetAsync("api/admin/import", Ct);

        Assert.Contains($"Success: {workspace.Name} {workspace.Id}", await Read<string[]>(response));
        Assert.True(await ReadBack(db => db.Workspaces.AnyAsync(w => w.Id == workspace.Id, Ct)));
        Assert.Equal((false, true), (File.Exists(path), File.Exists(path + ".imported")));
    }

    private async Task<(TestActor Admin, Data.Workspace Workspace, Data.Template Template)> SeedWorkspaceWithTemplate()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id);
        await Seed(workspace, template);
        await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        return (admin, workspace, template);
    }

    private async Task<byte[]> DownloadArchive(TestActor admin, string workspaceId)
    {
        var response = await Client(admin).PostAsync("api/admin/download", Body(new[] { workspaceId }), Ct);
        await AssertStatus(HttpStatusCode.OK, response);

        return await response.Content.ReadAsByteArrayAsync(Ct);
    }

    /// <summary>
    /// Removes the workspace row (its templates and workers go with it) and its document, if it has one. The
    /// docs folder may not exist yet: File.Delete throws for a missing directory, not for a missing file.
    /// </summary>
    private async Task RemoveWorkspace(string workspaceId)
    {
        await using (var db = NewContext())
            await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteDeleteAsync(Ct);

        string document = DocumentPath(workspaceId);

        if (File.Exists(document))
            File.Delete(document);
    }

    private static MultipartFormDataContent Archive(byte[] archive)
    {
        var file = new ByteArrayContent(archive);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");

        return new MultipartFormDataContent { { file, "files", "topomojo-export.zip" } };
    }

    private static async Task<JsonElement[]> ArchivedWorkspaces(HttpResponseMessage response)
    {
        await AssertStatus(HttpStatusCode.OK, response);
        using var zip = new ZipArchive(await response.Content.ReadAsStreamAsync(Ct));

        return [.. JsonDocument.Parse(await EntryText(zip, DataEntry)).RootElement.EnumerateArray().Select(e => e.Clone())];
    }

    private static async Task<string> EntryText(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());

        return await reader.ReadToEndAsync(Ct);
    }

    private static string Disk(Data.Template template) =>
        JsonSerializer.Deserialize<TopoMojo.Hypervisor.VmTemplate>(template.Detail).Disks[0].Path;

    private void WriteDocument(string workspaceId, string text)
    {
        Directory.CreateDirectory(factory.DocRoot);
        File.WriteAllText(DocumentPath(workspaceId), text);
    }

    private string DocumentPath(string workspaceId) => Path.Combine(factory.DocRoot, $"{workspaceId}.md");
}

/// <summary>
/// <c>api/admin/export</c> writes its archive into <c>_export</c> under the topo root. One host per class,
/// because the folder's presence is what these tests are about.
/// </summary>
public class AdminExportTests(DatabaseFixture fixture, AdminIsolatedFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AdminIsolatedFactory>
{
    /// <summary>Export leaves an empty file in the export folder.</summary>
    [Fact]
    public async Task Export_leaves_an_empty_file_in_the_export_folder()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var workspace = TestData.Workspace();
        await Seed(workspace);
        Directory.CreateDirectory(ExportFolder);

        var response = await Client(admin).PostAsync("api/admin/export", Body(new[] { workspace.Id }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        string archive = Assert.Single(Directory.GetFiles(ExportFolder, "*_export.zip"));
        Assert.Equal(0, new FileInfo(archive).Length);
    }

    private string ExportFolder => Path.Combine(factory.TopoRoot, "_export");
}

/// <summary>A host whose topo root has no <c>_export</c> folder, as a fresh deployment's has none.</summary>
public class AdminExportWithoutFolderTests(DatabaseFixture fixture, AdminIsolatedFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AdminIsolatedFactory>
{
    /// <summary>Export answers a server error when the topo root has no export folder.</summary>
    [Fact]
    public async Task Export_answers_a_server_error_when_the_export_folder_is_missing()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var workspace = TestData.Workspace();
        await Seed(workspace);

        var response = await Client(admin).PostAsync("api/admin/export", Body(new[] { workspace.Id }), Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.False(Directory.Exists(Path.Combine(factory.TopoRoot, "_export")));
    }
}

/// <summary>
/// <c>api/admin/import</c> reads only the top of the topo root, while <c>api/admin/export</c> writes into
/// <c>_export</c> below it, so an exported archive is imported only once someone moves it up.
/// </summary>
public class AdminImportFolderTests(DatabaseFixture fixture, AdminIsolatedFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AdminIsolatedFactory>
{
    [Fact]
    public async Task Import_leaves_an_archive_in_the_export_folder_alone()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string folder = Path.Combine(factory.TopoRoot, "_export");
        Directory.CreateDirectory(folder);
        string archive = Path.Combine(folder, $"{TestData.NewId()}_export.zip");
        File.WriteAllBytes(archive, []);

        var response = await Client(admin).GetAsync("api/admin/import", Ct);

        Assert.Empty(await Read<string[]>(response));
        Assert.True(File.Exists(archive));
    }
}
