// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using TopoMojo.Api.Features.Theme;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Features.Theme;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Admin;

/// <summary>
/// <c>api/admin/background</c> stores and clears the theme background under the web root, on a host of its
/// own so the run-wide host's theme stays unset.
/// </summary>
public class AdminBackgroundTests(DatabaseFixture fixture, AdminIsolatedFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AdminIsolatedFactory>
{
    [Fact]
    public async Task Upload_stores_the_background_and_returns_the_url_it_is_served_from()
    {
        var admin = await Admin();
        ThemeFolder.Clear(factory.WebRoot);

        var theme = await Read<ThemeInfo>(await Client(admin).PostAsync("api/admin/background", Upload("sky.PNG"), Ct));

        Assert.Equal("http://localhost/api/theme/background", theme.BackgroundUrl);
        Assert.Equal(["background.png"], ThemeFolder.Files(factory.WebRoot));
        Assert.Equal(ThemeFolder.Image, System.IO.File.ReadAllBytes(System.IO.Path.Combine(ThemeFolder.Path(factory.WebRoot), "background.png")));
    }

    [Fact]
    public async Task Upload_replaces_a_background_of_another_type()
    {
        var admin = await Admin();
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "background.jpg");

        var response = await Client(admin).PostAsync("api/admin/background", Upload("sky.webp"), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(["background.webp"], ThemeFolder.Files(factory.WebRoot));
    }

    [Fact]
    public async Task Upload_refuses_a_type_the_theme_does_not_serve_and_keeps_the_current_background()
    {
        var admin = await Admin();
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "background.png");

        var response = await Client(admin).PostAsync("api/admin/background", Upload("sky.gif"), Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Equal("Only png, jpg/jpeg, webp are allowed.", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(["background.png"], ThemeFolder.Files(factory.WebRoot));
    }

    [Fact]
    public async Task Upload_refuses_an_empty_file()
    {
        var admin = await Admin();
        ThemeFolder.Clear(factory.WebRoot);

        var response = await Client(admin).PostAsync("api/admin/background", Upload("sky.png", []), Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Equal("No file uploaded.", await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(ThemeFolder.Files(factory.WebRoot));
    }

    [Fact]
    public async Task Clear_removes_the_background()
    {
        var admin = await Admin();
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "background.jpeg");

        var theme = await Read<ThemeInfo>(await Client(admin).DeleteAsync("api/admin/background", Ct));

        Assert.Null(theme.BackgroundUrl);
        Assert.Empty(ThemeFolder.Files(factory.WebRoot));
    }

    /// <summary>Only the files the theme serves are cleared; anything else in the folder stays.</summary>
    [Fact]
    public async Task Clear_keeps_other_files_in_the_theme_folder()
    {
        var admin = await Admin();
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "background.png");
        ThemeFolder.Write(factory.WebRoot, "brand.png");

        var response = await Client(admin).DeleteAsync("api/admin/background", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(["brand.png"], ThemeFolder.Files(factory.WebRoot));
    }

    private Task<TestActor> Admin() => Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

    private static MultipartFormDataContent Upload(string fileName, byte[] bytes = null) =>
        new() { { new ByteArrayContent(bytes ?? ThemeFolder.Image), "File", fileName } };
}
