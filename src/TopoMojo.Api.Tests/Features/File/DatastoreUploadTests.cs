// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using DiscUtils.Iso9660;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using TopoMojo.Hypervisor.Exceptions;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Files;

/// <summary>
/// <c>FileUpload:UseDatastoreApi</c>: an upload is staged under <c>{TempRoot}/{key}/{user}/</c>, wrapped in
/// an ISO when it is not one, handed to the hypervisor's datastore at
/// <c>GetIsoDatastorePath(key, name)</c>, and the staged file removed. ISO deletes go to the datastore too.
/// </summary>
public class DatastoreUploadTests(DatabaseFixture fixture, DatastoreUploadFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<DatastoreUploadFactory>
{
    private static readonly byte[] Content = Encoding.ASCII.GetBytes("iso payload bytes");

    private async Task<(Data.Workspace Workspace, TestActor Editor)> SeedEditor()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        return (workspace, editor);
    }

    private string StagingDir(string key, TestActor actor) => Path.Combine(Factory.TempRoot, key, actor.Id);

    [Fact]
    public async Task Upload_hands_the_iso_to_the_datastore_and_removes_the_staged_file()
    {
        var (workspace, editor) = await SeedEditor();

        var response = await Client(editor).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var upload = Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.UploadFileToDatastore), workspace.Id));
        Assert.Equal(
            ($"[topomojo] iso/{workspace.Id}/tools.iso", Path.Combine(StagingDir(workspace.Id, editor), "tools.iso")),
            ((string)upload.Args[0], (string)upload.Args[1]));
        Assert.Equal(Content, Hypervisor.UploadedTo($"[topomojo] iso/{workspace.Id}/tools.iso"));
        Assert.Empty(FilesUnder(StagingDir(workspace.Id, editor)));
        Assert.Empty(FilesUnder(Path.Combine(Factory.IsoRoot, workspace.Id)));
    }

    [Fact]
    public async Task Upload_of_a_file_that_is_not_an_iso_hands_the_datastore_an_iso_named_after_it()
    {
        var (workspace, editor) = await SeedEditor();

        var response = await Client(editor).PostAsync(
            "api/file/upload", UploadForm("notes.txt", Content, groupKey: workspace.Id, size: Content.Length), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var upload = Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.UploadFileToDatastore), workspace.Id));
        Assert.Equal($"[topomojo] iso/{workspace.Id}/notes.txt.iso", upload.Args[0]);
        using var iso = new MemoryStream(Hypervisor.UploadedTo($"[topomojo] iso/{workspace.Id}/notes.txt.iso"));
        using var reader = new CDReader(iso, true);
        string entry = Assert.Single(reader.GetFiles("\\"));
        Assert.Equal("notes.txt", entry.TrimStart('\\').Split(';')[0]);
        using (var file = reader.OpenFile(entry, FileMode.Open))
        using (var copy = new MemoryStream())
        {
            file.CopyTo(copy);
            Assert.Equal(Content, copy.ToArray());
        }
        Assert.Empty(FilesUnder(StagingDir(workspace.Id, editor)));
    }

    [Fact]
    public async Task Upload_refused_by_the_group_key_check_stages_nothing_and_calls_no_datastore()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var viewer = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(viewer).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length), Ct), workspace.Id);

        Assert.Empty(FilesUnder(StagingDir(workspace.Id, viewer)));
    }

    [Fact]
    public async Task Upload_to_the_public_folder_is_refused_for_a_caller_who_is_not_an_administrator()
    {
        var (_, editor) = await SeedEditor();
        string publicKey = System.Guid.Empty.ToString();
        // a name of its own: other tests in this class upload to the same public folder
        string file = $"tools-{TestData.Short()}.iso";

        await AssertRefused(HttpStatusCode.InternalServerError, "Error", () => Client(editor).PostAsync(
            "api/file/upload", UploadForm(file, Content, size: Content.Length), Ct));

        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.UploadFileToDatastore), file));
        Assert.Empty(FilesUnder(StagingDir(publicKey, editor)));
    }

    [Fact]
    public async Task Upload_to_the_public_folder_is_handed_to_the_datastore_for_an_administrator()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string publicKey = System.Guid.Empty.ToString();
        string file = $"tools-{TestData.Short()}.iso";

        var response = await Client(admin).PostAsync(
            "api/file/upload", UploadForm(file, Content, size: Content.Length), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var upload = Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.UploadFileToDatastore), file));
        Assert.Equal($"[topomojo] iso/{publicKey}/{file}", upload.Args[0]);
    }

    /// <summary>A datastore failure is answered with a 500 whose message is hidden, and the staged file is removed.</summary>
    [Fact]
    public async Task Upload_answers_a_datastore_failure_with_a_server_error_and_removes_the_staged_file()
    {
        var (workspace, editor) = await SeedEditor();
        Hypervisor.FailWhen(nameof(IHypervisorService.UploadFileToDatastore), workspace.Id, new HypervisorException("Datastore unavailable"));

        var response = await Client(editor).PostAsync(
            "api/file/upload", UploadForm("tools.iso", Content, groupKey: workspace.Id, size: Content.Length), Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.UploadFileToDatastore), workspace.Id));
        Assert.Empty(FilesUnder(StagingDir(workspace.Id, editor)));
    }

    [Fact]
    public async Task Iso_delete_removes_the_file_from_the_datastore_for_an_editor()
    {
        var (workspace, editor) = await SeedEditor();

        var response = await Client(editor).DeleteAsync($"api/workspace/{workspace.Id}/iso?path={workspace.Id}/tools.iso", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var delete = Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteFileFromDatastore), workspace.Id));
        Assert.Equal($"[topomojo] iso/{workspace.Id}/tools.iso", delete.Args[0]);
    }
}
