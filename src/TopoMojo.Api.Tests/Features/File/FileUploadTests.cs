// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using DiscUtils.Iso9660;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;
using IoFile = System.IO.File;

namespace TopoMojo.Api.Tests.Features.Files;

/// <summary>
/// <c>POST api/file/upload</c> on the shipped configuration: the file is written under
/// <c>{IsoRoot}/{hypervisor ISO store path}</c>, and a file that is not an ISO is wrapped in one. The
/// group key names the workspace; with none, or the empty Guid, the file goes to the public area.
/// </summary>
public class FileUploadTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private static readonly byte[] Content = Encoding.ASCII.GetBytes("iso payload bytes");

    private string IsoDir(string key) => Path.Combine(Factory.IsoRoot, key);

    private async Task<Data.Workspace> SeedWorkspace()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        return workspace;
    }

    private static string UniqueIso() => $"tools-{TestData.Short()}.iso";

    // F7: the group-key check

    [Fact]
    public async Task Upload_to_a_workspace_stores_the_iso_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        var stored = await Read<bool>(await Client(editor).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length), Ct));

        Assert.True(stored);
        Assert.Equal(Content, IoFile.ReadAllBytes(Path.Combine(IsoDir(workspace.Id), "tools.iso")));
    }

    /// <summary>The group-key refusal is answered with a 500 whose message is hidden.</summary>
    [Fact]
    public async Task Upload_to_a_workspace_is_refused_with_a_server_error_for_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(viewer).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length), Ct), workspace.Id);

        Assert.Empty(FilesUnder(IsoDir(workspace.Id)));
    }

    // Same case as Upload_to_a_workspace_is_refused_with_a_server_error_for_a_worker_without_edit.
    [Fact]
    public async Task Upload_to_a_workspace_is_refused_with_a_server_error_for_an_editor_of_another_workspace()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        var editor = await Actor().WorkerOn(other.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(editor).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length), Ct), workspace.Id);

        Assert.Empty(FilesUnder(IsoDir(workspace.Id)));
    }

    [Fact]
    public async Task Upload_to_a_workspace_is_allowed_to_an_administrator_who_is_not_a_worker()
    {
        var workspace = await SeedWorkspace();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var response = await Client(admin).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(["tools.iso"], FilesUnder(IsoDir(workspace.Id)));
    }

    [Fact]
    public async Task Upload_without_a_group_key_is_refused_for_a_caller_who_is_not_an_administrator()
    {
        var caller = await Actor().SeedAsync(Ct);
        string file = UniqueIso();

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(caller).PostAsync(
            "api/file/upload", UploadForm(file, Content, size: Content.Length), Ct));

        Assert.False(IoFile.Exists(Path.Combine(IsoDir(PublicIsoKey), file)));
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("00000000000000000000000000000000")]
    public async Task Upload_with_the_empty_group_key_is_refused_for_a_caller_who_is_not_an_administrator(string groupKey)
    {
        var caller = await Actor().SeedAsync(Ct);
        string file = UniqueIso();

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(caller).PostAsync(
            "api/file/upload", UploadForm(file, Content, groupKey: groupKey, size: Content.Length), Ct));

        Assert.False(IoFile.Exists(Path.Combine(IsoDir(PublicIsoKey), file)));
        Assert.False(IoFile.Exists(Path.Combine(IsoDir(groupKey), file)));
    }

    [Theory]
    [InlineData(UserRole.Creator)]
    [InlineData(UserRole.Builder)]
    [InlineData(UserRole.Observer)]
    public async Task Upload_to_the_public_folder_is_refused_for_a_role_below_administrator(UserRole role)
    {
        var caller = await Actor().WithRole(role).SeedAsync(Ct);
        string file = UniqueIso();

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(caller).PostAsync(
            "api/file/upload", UploadForm(file, Content, groupKey: PublicIsoKey, size: Content.Length), Ct));

        Assert.False(IoFile.Exists(Path.Combine(IsoDir(PublicIsoKey), file)));
    }

    [Fact]
    public async Task Upload_to_the_public_folder_is_refused_for_an_editor_of_a_workspace()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);
        string file = UniqueIso();

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(editor).PostAsync(
            "api/file/upload", UploadForm(file, Content, groupKey: PublicIsoKey, size: Content.Length), Ct));

        Assert.False(IoFile.Exists(Path.Combine(IsoDir(PublicIsoKey), file)));
    }

    [Fact]
    public async Task A_refused_upload_leaves_an_existing_public_iso_unchanged()
    {
        var caller = await Actor().SeedAsync(Ct);
        string file = UniqueIso();
        Directory.CreateDirectory(IsoDir(PublicIsoKey));
        string path = Path.Combine(IsoDir(PublicIsoKey), file);
        byte[] original = Encoding.ASCII.GetBytes("original public iso");
        IoFile.WriteAllBytes(path, original);

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(caller).PostAsync(
            "api/file/upload", UploadForm(file, Content, size: Content.Length), Ct));

        Assert.Equal(original, IoFile.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Upload_to_the_public_folder_is_allowed_to_an_administrator(string groupKey)
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string file = UniqueIso();

        var response = await Client(admin).PostAsync(
            "api/file/upload", UploadForm(file, Content, groupKey: groupKey, size: Content.Length), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(Content, IoFile.ReadAllBytes(Path.Combine(IsoDir(PublicIsoKey), file)));
    }

    // Behaviour

    [Fact]
    public async Task Upload_of_a_file_that_is_not_an_iso_stores_it_wrapped_in_an_iso()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).PostAsync(
            "api/file/upload", UploadForm("notes.txt", Content, groupKey: workspace.Id, size: Content.Length), Ct));

        Assert.Equal(["notes.txt.iso"], FilesUnder(IsoDir(workspace.Id)));
        using var iso = IoFile.OpenRead(Path.Combine(IsoDir(workspace.Id), "notes.txt.iso"));
        using var reader = new CDReader(iso, true);
        Assert.Equal(["notes.txt"], reader.GetFiles("\\").Select(f => f.TrimStart('\\').Split(';')[0]));
    }

    [Fact]
    public async Task Upload_stores_the_file_under_the_name_field_rather_than_its_filename()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length, name: "renamed.iso"), Ct));

        Assert.Equal(["renamed.iso"], FilesUnder(IsoDir(workspace.Id)));
    }

    [Fact]
    public async Task Upload_strips_spaces_and_path_separators_from_the_stored_name()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(editor).PostAsync(
            "api/file/upload", UploadForm("../My Tools.iso", Content, groupKey: workspace.Id, size: Content.Length), Ct));

        Assert.Equal(["..MyTools.iso"], FilesUnder(IsoDir(workspace.Id)));
    }

    [Fact]
    public async Task Upload_records_its_progress_under_the_monitor_key()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        string monitorKey = TestData.NewId();
        await AssertStatus(HttpStatusCode.OK, await Client(editor).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length, monitorKey: monitorKey), Ct));

        var progress = await Read<int>(await Client(editor).GetAsync($"api/file/progress/{monitorKey}", Ct));

        Assert.Equal(100, progress);
    }

    [Fact]
    public async Task Upload_records_its_progress_under_the_group_key_and_filename_without_a_monitor_key()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        await AssertStatus(HttpStatusCode.OK, await Client(editor).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length), Ct));

        var progress = await Read<int>(await Client(editor).GetAsync($"api/file/progress/{workspace.Id}-tools.iso", Ct));

        Assert.Equal(100, progress);
    }

    // F6: GET api/file/progress/{id}, no gate

    [Fact]
    public async Task Progress_of_an_unknown_key_is_minus_one_for_any_caller()
    {
        var caller = await Actor().SeedAsync(Ct);

        var progress = await Read<int>(await Client(caller).GetAsync($"api/file/progress/{TestData.NewId()}", Ct));

        Assert.Equal(-1, progress);
    }

    [Fact]
    public async Task Upload_that_is_not_multipart_is_refused_as_an_invalid_operation()
    {
        var caller = await Actor().SeedAsync(Ct);

        var response = await Client(caller).PostAsync("api/file/upload", new StringContent("bytes", Encoding.UTF8, "application/octet-stream"), Ct);

        await AssertError(HttpStatusCode.BadRequest, "InvalidOperation", response);
    }

    /// <summary>An upload that declares no size is answered with a 500 and leaves an empty file.</summary>
    [Fact]
    public async Task Upload_without_a_declared_size_answers_a_server_error_and_leaves_an_empty_file()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).PostAsync("api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id), Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Equal(0, new FileInfo(Path.Combine(IsoDir(workspace.Id), "tools.iso")).Length);
    }
}
