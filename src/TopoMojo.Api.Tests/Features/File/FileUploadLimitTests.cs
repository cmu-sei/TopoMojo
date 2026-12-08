// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Tests.Support;
using Xunit;
using IoFile = System.IO.File;

namespace TopoMojo.Api.Tests.Features.Files;

/// <summary>
/// <c>FileUpload:MaxFileBytes</c>: <c>FileController.UploadWorkspaceFile</c> compares the limit with the
/// <c>size</c> the client declares in the metadata. The limit it also hands the upload handler as
/// <c>MultipartBodyLengthLimit</c> is set on form options the handler's reader never reads.
/// </summary>
public class FileUploadLimitTests(DatabaseFixture fixture, UploadLimitFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<UploadLimitFactory>
{
    private string IsoDir(string key) => Path.Combine(Factory.IsoRoot, key);

    private async Task<(Data.Workspace Workspace, TestActor Editor)> SeedEditor()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        return (workspace, editor);
    }

    [Fact]
    public async Task Upload_within_the_limit_is_stored()
    {
        var (workspace, editor) = await SeedEditor();
        byte[] content = new byte[UploadLimitFactory.MaxFileBytes];

        var response = await Client(editor).PostAsync(
            "api/file/upload", UploadForm("small.iso", content, groupKey: workspace.Id, size: content.Length), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(content.Length, new FileInfo(Path.Combine(IsoDir(workspace.Id), "small.iso")).Length);
    }

    /// <summary>An upload declaring more than the limit is answered with a 500 whose message is hidden.</summary>
    [Fact]
    public async Task Upload_declaring_more_than_the_limit_answers_a_server_error_and_stores_nothing()
    {
        var (workspace, editor) = await SeedEditor();
        byte[] content = new byte[UploadLimitFactory.MaxFileBytes + 1];

        var response = await Client(editor).PostAsync(
            "api/file/upload", UploadForm("large.iso", content, groupKey: workspace.Id, size: content.Length), Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Empty(FilesUnder(IsoDir(workspace.Id)));
    }

    /// <summary>A file larger than the limit is stored when the client declares a size within it.</summary>
    [Fact]
    public async Task Upload_larger_than_the_limit_is_stored_when_it_declares_a_size_within_the_limit()
    {
        var (workspace, editor) = await SeedEditor();
        byte[] content = Enumerable.Repeat((byte)7, (int)UploadLimitFactory.MaxFileBytes * 50).ToArray();

        var response = await Client(editor).PostAsync(
            "api/file/upload", UploadForm("large.iso", content, groupKey: workspace.Id, size: 10), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(content, IoFile.ReadAllBytes(Path.Combine(IsoDir(workspace.Id), "large.iso")));
    }
}
