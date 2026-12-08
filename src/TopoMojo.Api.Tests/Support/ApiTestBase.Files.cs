// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace TopoMojo.Api.Tests.Support;

public abstract partial class ApiTestBase
{
    /// <summary>The public ISO area's group key: the empty Guid, which <c>FileController</c> treats as public.</summary>
    protected static readonly string PublicIsoKey = Guid.Empty.ToString();

    /// <summary>
    /// A body for <c>api/file/upload</c> as the UI sends it: one form-data part holding the metadata as
    /// <c>key=value&amp;...</c> (the handler parses it without decoding), then the file part.
    /// </summary>
    /// <param name="fileName">The file part's filename (the upload's <c>original-name</c>).</param>
    /// <param name="content">The file's bytes.</param>
    /// <param name="groupKey">The <c>group-key</c>: the workspace id, or none for the public area.</param>
    /// <param name="size">The <c>size</c> the client declares; none leaves the field out.</param>
    /// <param name="monitorKey">The <c>monitor-key</c> progress is recorded under.</param>
    /// <param name="name">The <c>name</c> the file is stored under instead of its filename.</param>
    protected static MultipartFormDataContent UploadForm(
        string fileName,
        byte[] content,
        string groupKey = null,
        long? size = null,
        string monitorKey = null,
        string name = null)
    {
        var fields = new List<string>();

        if (groupKey is not null)
            fields.Add($"group-key={groupKey}");
        if (size is not null)
            fields.Add($"size={size}");
        if (monitorKey is not null)
            fields.Add($"monitor-key={monitorKey}");
        if (name is not null)
            fields.Add($"name={name}");

        var form = new MultipartFormDataContent
        {
            { new StringContent(string.Join('&', fields), Encoding.UTF8), "meta" }
        };

        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);

        return form;
    }

    /// <summary>A body for <c>api/image/{id}</c>: one <c>file</c> part.</summary>
    protected static MultipartFormDataContent ImageForm(string fileName, byte[] content)
    {
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");

        return new MultipartFormDataContent { { file, "file", fileName } };
    }

    /// <summary>Every file under <paramref name="directory"/>, relative to it, or none when it does not exist.</summary>
    protected static string[] FilesUnder(string directory) =>
        Directory.Exists(directory)
            ? [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(directory, f))
                .Order(StringComparer.Ordinal)]
            : [];
}
