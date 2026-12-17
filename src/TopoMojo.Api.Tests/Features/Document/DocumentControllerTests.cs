// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Documents;

/// <summary>
/// <c>DocumentController</c>: a workspace's markdown document (<c>{DocRoot}/{id}.md</c>) and its images
/// (<c>{DocRoot}/{id}/</c>). Every action asks <c>workspaceService.CanEdit</c>: a worker holding Editor
/// (or Manager) on that workspace. There is no validator, so an unknown id is refused by the gate too.
/// </summary>
public class DocumentControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private static readonly byte[] Png = Encoding.ASCII.GetBytes("png bytes");

    private string DocPath(string workspaceId) => Path.Combine(Factory.DocRoot, workspaceId + ".md");

    private string ImageDir(string workspaceId) => Path.Combine(Factory.DocRoot, workspaceId);

    private async Task<Data.Workspace> SeedWorkspace()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        return workspace;
    }

    private void WriteDocument(string workspaceId, string text)
    {
        Directory.CreateDirectory(Factory.DocRoot);
        File.WriteAllText(DocPath(workspaceId), text);
    }

    private void WriteImage(string workspaceId, string fileName)
    {
        Directory.CreateDirectory(ImageDir(workspaceId));
        File.WriteAllBytes(Path.Combine(ImageDir(workspaceId), fileName), Png);
    }

    // F1: GET api/document/{id}

    [Fact]
    public async Task Load_document_returns_the_markdown_to_an_editor()
    {
        var workspace = await SeedWorkspace();
        WriteDocument(workspace.Id, "# Lab guide");
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        var response = await Client(editor).GetAsync($"api/document/{workspace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal("# Lab guide", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Load_document_is_forbidden_to_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        WriteDocument(workspace.Id, "# Lab guide");
        var viewer = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        await AssertForbidden(() => Client(viewer).GetAsync($"api/document/{workspace.Id}", Ct), workspace.Id);
    }

    [Fact]
    public async Task Load_document_is_forbidden_to_an_editor_of_another_workspace()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        WriteDocument(workspace.Id, "# Lab guide");
        var editor = await Actor().WorkerOn(other.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertForbidden(() => Client(editor).GetAsync($"api/document/{workspace.Id}", Ct), workspace.Id);
    }

    [Fact]
    public async Task Load_document_answers_an_empty_string_when_there_is_no_document()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).GetAsync($"api/document/{workspace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));
    }

    // F2: PUT api/document/{id}

    [Fact]
    public async Task Save_document_writes_the_markdown_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        var response = await Client(editor).PutAsync($"api/document/{workspace.Id}", Body("# New guide"), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal("# New guide", File.ReadAllText(DocPath(workspace.Id)));
    }

    [Fact]
    public async Task Save_document_by_a_manager_overwrites_the_document()
    {
        var workspace = await SeedWorkspace();
        WriteDocument(workspace.Id, "# Old guide");
        var manager = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).PutAsync($"api/document/{workspace.Id}", Body("# Replaced"), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal("# Replaced", File.ReadAllText(DocPath(workspace.Id)));
    }

    [Fact]
    public async Task Save_document_is_forbidden_to_a_worker_without_edit_and_leaves_the_file()
    {
        var workspace = await SeedWorkspace();
        WriteDocument(workspace.Id, "# Old guide");
        var viewer = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        await AssertForbidden(() => Client(viewer).PutAsync($"api/document/{workspace.Id}", Body("# Defaced"), Ct), workspace.Id);

        Assert.Equal("# Old guide", File.ReadAllText(DocPath(workspace.Id)));
    }

    [Fact]
    public async Task Save_document_is_forbidden_to_an_editor_of_another_workspace_and_writes_nothing()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        var editor = await Actor().WorkerOn(other.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertForbidden(() => Client(editor).PutAsync($"api/document/{workspace.Id}", Body("# Defaced"), Ct), workspace.Id);

        Assert.False(File.Exists(DocPath(workspace.Id)));
    }

    // F3: GET api/images/{id}

    [Fact]
    public async Task List_images_names_the_files_in_the_workspace_image_folder_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        WriteImage(workspace.Id, "diagram.png");
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        var images = await Read<ImageFile[]>(await Client(editor).GetAsync($"api/images/{workspace.Id}", Ct));

        Assert.Equal("diagram.png", Assert.Single(images).Filename);
    }

    [Fact]
    public async Task List_images_is_empty_when_the_workspace_has_no_image_folder()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var images = await Read<ImageFile[]>(await Client(editor).GetAsync($"api/images/{workspace.Id}", Ct));

        Assert.Empty(images);
    }

    [Fact]
    public async Task List_images_is_forbidden_to_a_worker_without_edit()
    {
        var workspace = await SeedWorkspace();
        WriteImage(workspace.Id, "diagram.png");
        var viewer = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        await AssertForbidden(() => Client(viewer).GetAsync($"api/images/{workspace.Id}", Ct), workspace.Id);
    }

    // F4: DELETE api/image/{id}?filename=

    [Fact]
    public async Task Delete_image_removes_the_file_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        WriteImage(workspace.Id, "diagram.png");
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        var response = await Client(editor).DeleteAsync($"api/image/{workspace.Id}?filename=diagram.png", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Empty(FilesUnder(ImageDir(workspace.Id)));
    }

    [Fact]
    public async Task Delete_image_is_forbidden_to_a_worker_without_edit_and_keeps_the_file()
    {
        var workspace = await SeedWorkspace();
        WriteImage(workspace.Id, "diagram.png");
        var viewer = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        await AssertForbidden(() => Client(viewer).DeleteAsync($"api/image/{workspace.Id}?filename=diagram.png", Ct), workspace.Id);

        Assert.Equal(["diagram.png"], FilesUnder(ImageDir(workspace.Id)));
    }

    [Fact]
    public async Task Delete_image_refuses_a_filename_that_reaches_the_workspace_document()
    {
        var workspace = await SeedWorkspace();
        WriteDocument(workspace.Id, "# Lab guide");
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).DeleteAsync($"api/image/{workspace.Id}?filename=..%2F{workspace.Id}.md", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.True(File.Exists(DocPath(workspace.Id)));
    }

    [Fact]
    public async Task Delete_image_answers_bad_request_for_a_file_that_does_not_exist()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).DeleteAsync($"api/image/{workspace.Id}?filename=missing.png", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
    }

    // F5: POST api/image/{id}

    [Fact]
    public async Task Upload_image_stores_the_file_under_a_suffixed_sanitized_name_for_an_editor()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        var image = await Read<ImageFile>(await Client(editor).PostAsync($"api/image/{workspace.Id}", ImageForm("network map.png", Png), Ct));

        Assert.Matches("^network_map-[0-9]+\\.png$", image.Filename);
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(ImageDir(workspace.Id), image.Filename)));
    }

    // Same case as Upload_image_answers_a_name_without_an_extension_with_an_argument_error.
    [Fact]
    public async Task Upload_image_answers_a_name_longer_than_fifty_characters_with_an_argument_error()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        string longName = new string('a', 60) + ".png";

        var response = await Client(editor).PostAsync($"api/image/{workspace.Id}", ImageForm(longName, Png), Ct);

        await AssertError(HttpStatusCode.BadRequest, "Argument The value cannot be an empty string. (Parameter 'oldValue')", response);
        Assert.Empty(FilesUnder(ImageDir(workspace.Id)));
    }

    [Fact]
    public async Task Upload_image_is_forbidden_to_a_worker_without_edit_and_writes_nothing()
    {
        var workspace = await SeedWorkspace();
        var viewer = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.None).SeedAsync(Ct);

        await AssertForbidden(() => Client(viewer).PostAsync($"api/image/{workspace.Id}", ImageForm("diagram.png", Png), Ct), workspace.Id);

        Assert.Empty(FilesUnder(ImageDir(workspace.Id)));
    }

    [Fact]
    public async Task Upload_image_is_forbidden_to_an_editor_of_another_workspace_and_writes_nothing()
    {
        var workspace = await SeedWorkspace();
        var other = await SeedWorkspace();
        var editor = await Actor().WorkerOn(other.Id, TopoMojo.Permission.Editor).SeedAsync(Ct);

        await AssertForbidden(() => Client(editor).PostAsync($"api/image/{workspace.Id}", ImageForm("diagram.png", Png), Ct), workspace.Id);

        Assert.Empty(FilesUnder(ImageDir(workspace.Id)));
    }

    /// <summary>An image with no extension is answered with an argument error.</summary>
    [Fact]
    public async Task Upload_image_answers_a_name_without_an_extension_with_an_argument_error()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var response = await Client(editor).PostAsync($"api/image/{workspace.Id}", ImageForm("diagram", Png), Ct);

        await AssertError(HttpStatusCode.BadRequest, "Argument The value cannot be an empty string. (Parameter 'oldValue')", response);
        Assert.Empty(FilesUnder(ImageDir(workspace.Id)));
    }

    /// <summary>An upload with no file part is answered with a 500.</summary>
    [Fact]
    public async Task Upload_image_answers_a_request_without_a_file_with_a_server_error()
    {
        var workspace = await SeedWorkspace();
        var editor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        var empty = new System.Net.Http.MultipartFormDataContent { { new System.Net.Http.StringContent("x"), "note" } };

        var response = await Client(editor).PostAsync($"api/image/{workspace.Id}", empty, Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Empty(FilesUnder(ImageDir(workspace.Id)));
    }
}
