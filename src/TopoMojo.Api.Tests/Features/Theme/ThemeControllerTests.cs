// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using TopoMojo.Api.Features.Theme;
using TopoMojo.Api.Tests.Features.Admin;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Theme;

/// <summary>
/// The theme is read before sign-in, so <c>ThemeController</c> is anonymous. Every caller here is
/// <c>Client()</c>, which carries no identity. One host for the class, whose theme folder each test
/// arranges.
/// </summary>
public class ThemeControllerTests(DatabaseFixture fixture, AdminIsolatedFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AdminIsolatedFactory>
{
    [Fact]
    public async Task Theme_without_a_background_names_none()
    {
        ThemeFolder.Clear(factory.WebRoot);

        var theme = await Read<ThemeInfo>(await Client().GetAsync("api/theme", Ct));

        Assert.Null(theme.BackgroundUrl);
    }

    [Fact]
    public async Task Theme_names_the_uploaded_background()
    {
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "background.webp");

        var theme = await Read<ThemeInfo>(await Client().GetAsync("api/theme", Ct));

        Assert.Equal("http://localhost/api/theme/background", theme.BackgroundUrl);
    }

    [Fact]
    public async Task Background_is_served_with_its_type_and_revalidation_headers()
    {
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "background.webp");

        var response = await Client().GetAsync("api/theme/background", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(ThemeFolder.Image, await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal((true, TimeSpan.Zero, true), (response.Headers.CacheControl.Public, response.Headers.CacheControl.MaxAge, response.Headers.CacheControl.MustRevalidate));
        Assert.NotNull(response.Content.Headers.LastModified);
    }

    [Fact]
    public async Task Background_is_not_found_when_none_was_uploaded()
    {
        ThemeFolder.Clear(factory.WebRoot);

        var response = await Client().GetAsync("api/theme/background", Ct);

        await AssertStatus(HttpStatusCode.NotFound, response);
    }

    [Fact]
    public async Task Background_is_not_modified_since_a_time_after_it_was_written()
    {
        ThemeFolder.Clear(factory.WebRoot);
        string path = ThemeFolder.Write(factory.WebRoot, "background.png");
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/theme/background");
        request.Headers.IfModifiedSince = File.GetLastWriteTimeUtc(path).AddMinutes(1);

        var response = await Client().SendAsync(request, Ct);

        await AssertStatus(HttpStatusCode.NotModified, response);
    }

    [Fact]
    public async Task Background_is_served_when_it_changed_since_the_time_given()
    {
        ThemeFolder.Clear(factory.WebRoot);
        string path = ThemeFolder.Write(factory.WebRoot, "background.png");
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/theme/background");
        request.Headers.IfModifiedSince = File.GetLastWriteTimeUtc(path).AddMinutes(-1);

        var response = await Client().SendAsync(request, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }
}

/// <summary><c>Ui:Branding:BackgroundImageUrl</c> naming a file in the theme folder takes precedence over an upload.</summary>
public class BrandedThemeTests(DatabaseFixture fixture, BrandedThemeFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BrandedThemeFactory>
{
    [Fact]
    public async Task Theme_names_the_configured_image_before_an_uploaded_background()
    {
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "brand.png");
        ThemeFolder.Write(factory.WebRoot, "background.png");

        var theme = await Read<ThemeInfo>(await Client().GetAsync("api/theme", Ct));

        Assert.Equal("http://localhost/theme/brand.png", theme.BackgroundUrl);
    }

    [Fact]
    public async Task Theme_falls_back_to_the_upload_when_the_configured_image_is_missing()
    {
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "background.png");

        var theme = await Read<ThemeInfo>(await Client().GetAsync("api/theme", Ct));

        Assert.Equal("http://localhost/api/theme/background", theme.BackgroundUrl);
    }

    /// <summary>The url the theme names is served by the static files ahead of authentication.</summary>
    [Fact]
    public async Task The_configured_image_is_served_to_an_anonymous_caller()
    {
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "brand.png");

        var response = await Client().GetAsync(BrandedThemeFactory.ConfiguredImage, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(ThemeFolder.Image, await response.Content.ReadAsByteArrayAsync(Ct));
    }
}

/// <summary>A configured image written with a leading slash.</summary>
public class RootedBrandingThemeTests(DatabaseFixture fixture, RootedBrandingFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<RootedBrandingFactory>
{
    /// <summary>A configured image with a leading slash is passed over for the uploaded background.</summary>
    [Fact]
    public async Task Theme_names_the_upload_when_the_configured_image_has_a_leading_slash()
    {
        ThemeFolder.Clear(factory.WebRoot);
        ThemeFolder.Write(factory.WebRoot, "brand.png");
        ThemeFolder.Write(factory.WebRoot, "background.png");

        var theme = await Read<ThemeInfo>(await Client().GetAsync("api/theme", Ct));

        Assert.Equal("http://localhost/api/theme/background", theme.BackgroundUrl);
    }
}

/// <summary>An absolute <c>Ui:Branding:BackgroundImageUrl</c> is not named by the theme.</summary>
public class AbsoluteBrandingThemeTests(DatabaseFixture fixture, AbsoluteBrandingFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AbsoluteBrandingFactory>
{
    [Fact]
    public async Task Theme_names_no_image_for_an_absolute_configured_url()
    {
        ThemeFolder.Clear(factory.WebRoot);

        var theme = await Read<ThemeInfo>(await Client().GetAsync("api/theme", Ct));

        Assert.Null(theme.BackgroundUrl);
    }
}
