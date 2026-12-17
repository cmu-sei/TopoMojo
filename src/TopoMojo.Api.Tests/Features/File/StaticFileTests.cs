// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.IO;
using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Tests.Support;
using Xunit;
using IoFile = System.IO.File;

namespace TopoMojo.Api.Tests.Features.Files;

/// <summary>
/// <c>Startup.Configure</c> calls <c>UseStaticFiles()</c> before <c>UseAuthentication()</c>, over the web
/// root that holds the document root (<c>wwwroot/docs</c>) and the ISO root (<c>wwwroot/isos</c>) in the
/// shipped layout, which the factory mirrors.
/// </summary>
public class StaticFileTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        IoFile.WriteAllText(path, content);
    }

    /// <summary>A workspace document is served to a caller with no identity.</summary>
    [Fact]
    public async Task A_workspace_document_is_served_to_an_anonymous_caller()
    {
        string workspaceId = TestData.NewId();
        Write(Path.Combine(Factory.DocRoot, workspaceId + ".md"), "# Lab guide");

        var response = await Client().GetAsync($"docs/{workspaceId}.md", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal("# Lab guide", await response.Content.ReadAsStringAsync(Ct));
    }

    // Same case as A_workspace_document_is_served_to_an_anonymous_caller.
    [Fact]
    public async Task A_workspace_document_image_is_served_to_an_anonymous_caller()
    {
        string workspaceId = TestData.NewId();
        Write(Path.Combine(Factory.DocRoot, workspaceId, "diagram.png"), "png");

        var response = await Client().GetAsync($"docs/{workspaceId}/diagram.png", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal("png", await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>
    /// The static file provider knows no content type for <c>.iso</c>, so the ISO root is not served even
    /// though it lies under the web root.
    /// </summary>
    [Fact]
    public async Task A_workspace_iso_is_not_served_to_an_anonymous_caller()
    {
        string workspaceId = TestData.NewId();
        Write(Path.Combine(Factory.IsoRoot, workspaceId, "tools.iso"), "iso bytes");

        var response = await Client().GetAsync($"isos/{workspaceId}/tools.iso", Ct);

        await AssertStatus(HttpStatusCode.NotFound, response);
    }

    [Fact]
    public async Task A_missing_document_is_not_found_for_an_anonymous_caller()
    {
        var response = await Client().GetAsync($"docs/{TestData.NewId()}.md", Ct);

        await AssertStatus(HttpStatusCode.NotFound, response);
    }
}
