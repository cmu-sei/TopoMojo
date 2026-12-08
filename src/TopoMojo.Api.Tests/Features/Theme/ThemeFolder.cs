// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.IO;
using System.Linq;

namespace TopoMojo.Api.Tests.Features.Theme;

/// <summary>
/// The <c>theme</c> folder under a host's web root, which <c>ThemeController</c> reads and
/// <c>AdminController</c>'s background routes write. Tests sharing one host arrange it explicitly.
/// </summary>
public static class ThemeFolder
{
    /// <summary>Some bytes standing for an image: the routes never decode it.</summary>
    public static readonly byte[] Image = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x01, 0x02];

    public static string Path(string webRoot) => System.IO.Path.Combine(webRoot, "theme");

    /// <summary>Removes the folder and everything in it.</summary>
    public static void Clear(string webRoot)
    {
        if (Directory.Exists(Path(webRoot)))
            Directory.Delete(Path(webRoot), recursive: true);
    }

    /// <summary>Writes <paramref name="name"/> into the folder and returns its path.</summary>
    public static string Write(string webRoot, string name)
    {
        Directory.CreateDirectory(Path(webRoot));
        string path = System.IO.Path.Combine(Path(webRoot), name);
        File.WriteAllBytes(path, Image);

        return path;
    }

    public static string[] Files(string webRoot) =>
        Directory.Exists(Path(webRoot))
            ? [.. Directory.GetFiles(Path(webRoot)).Select(System.IO.Path.GetFileName).Order()]
            : [];
}
