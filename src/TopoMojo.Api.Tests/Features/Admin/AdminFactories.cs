// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Collections.Generic;
using TopoMojo.Api.Tests.Support;

namespace TopoMojo.Api.Tests.Features.Admin;

/// <summary>
/// A host of its own for one test class: its own folders (web root, theme, documents, the import and
/// export folder), its own memory cache (the admin error log) and its own hypervisor. For routes that read
/// or write a whole folder (import, the janitor's document sweep, the theme background), where the
/// run-wide host's folders hold every other test's files.
/// </summary>
public sealed class AdminIsolatedFactory : TopoMojoAppFactory
{
}

/// <summary>A host with <c>Core:EnableTemplateSources</c> on: the Disks tab and <c>api/admin/template-sources</c>.</summary>
public sealed class TemplateSourcesEnabledFactory : TopoMojoAppFactory
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
    [
        new("Core:EnableTemplateSources", "true"),
    ];
}
