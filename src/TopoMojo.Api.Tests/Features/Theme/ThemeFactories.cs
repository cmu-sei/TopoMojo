// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Collections.Generic;
using TopoMojo.Api.Tests.Support;

namespace TopoMojo.Api.Tests.Features.Theme;

/// <summary>A host whose <c>Ui:Branding:BackgroundImageUrl</c> names a file under the theme folder.</summary>
public sealed class BrandedThemeFactory : TopoMojoAppFactory
{
    /// <summary>The configured image, relative to the web root, in the form <c>appsettings.conf</c> shows.</summary>
    public const string ConfiguredImage = "theme/brand.png";

    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
    [
        new("Ui:Branding:BackgroundImageUrl", ConfiguredImage),
    ];
}

/// <summary>A host whose <c>Ui:Branding:BackgroundImageUrl</c> names the same file with a leading slash.</summary>
public sealed class RootedBrandingFactory : TopoMojoAppFactory
{
    public const string ConfiguredImage = "/theme/brand.png";

    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
    [
        new("Ui:Branding:BackgroundImageUrl", ConfiguredImage),
    ];
}

/// <summary>A host whose <c>Ui:Branding:BackgroundImageUrl</c> is an absolute url.</summary>
public sealed class AbsoluteBrandingFactory : TopoMojoAppFactory
{
    public const string ConfiguredImage = "https://cdn.example.test/brand.png";

    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
    [
        new("Ui:Branding:BackgroundImageUrl", ConfiguredImage),
    ];
}
