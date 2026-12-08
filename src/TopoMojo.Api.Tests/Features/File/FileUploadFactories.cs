// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Collections.Generic;
using TopoMojo.Api.Tests.Support;

namespace TopoMojo.Api.Tests.Features.Files;

/// <summary>A host whose uploads are limited to <see cref="MaxFileBytes"/> bytes (<c>FileUpload:MaxFileBytes</c>).</summary>
public sealed class UploadLimitFactory : TopoMojoAppFactory
{
    public const long MaxFileBytes = 100;

    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new("FileUpload:MaxFileBytes", MaxFileBytes.ToString())];
}

/// <summary>
/// A host that stages uploads in its temp root and hands them to the hypervisor's datastore
/// (<c>FileUpload:UseDatastoreApi</c>), as on a VMware Cloud host with no NFS ISO share.
/// </summary>
public sealed class DatastoreUploadFactory : TopoMojoAppFactory
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new("FileUpload:UseDatastoreApi", "true")];
}
