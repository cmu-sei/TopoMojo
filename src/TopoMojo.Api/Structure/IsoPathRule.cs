// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

namespace TopoMojo.Api.Extensions
{
    /// <summary>
    /// Which ISO paths a template, a challenge or a VM may name. An ISO path is relative to the ISO store:
    /// <c>&lt;folder&gt;/&lt;file&gt;</c>, where the folder is a workspace or gamespace id, or the public
    /// folder (<see cref="Guid.Empty"/>).
    /// </summary>
    public static class IsoPathRule
    {
        public static readonly string PublicFolder = Guid.Empty.ToString();

        /// <summary>
        /// A path that names a datastore (<c>[</c>), starts at a root (<c>/</c>), uses a backslash, or has a
        /// <c>..</c> segment.
        /// </summary>
        public static bool IsMalformed(string path)
        {
            return path.Contains('[')
                || path.StartsWith('/')
                || path.Contains('\\')
                || HasParentSegment(path);
        }

        /// <summary>
        /// Whether a <c>..</c> segment appears in <paramref name="path"/> as the hypervisor reads it: backslashes
        /// count as slashes, and a <c>[datastore]</c> prefix ends a segment.
        /// </summary>
        public static bool HasParentSegment(string path)
        {
            return path.Split('/', '\\', ']').Any(segment => segment.Trim() == "..");
        }

        /// <summary>
        /// Whether <paramref name="path"/> is well formed and its first folder is the public folder or one of
        /// <paramref name="folders"/>.
        /// </summary>
        public static bool IsInFolder(string path, params string[] folders)
        {
            if (string.IsNullOrEmpty(path) || IsMalformed(path))
                return false;

            int slash = path.IndexOf('/');
            if (slash <= 0)
                return false;

            string folder = path[..slash];

            return SameFolder(folder, PublicFolder)
                || folders.Any(f => !string.IsNullOrEmpty(f) && SameFolder(folder, f));
        }

        /// <summary>Folder names compare without case, and two guids compare whatever their format.</summary>
        private static bool SameFolder(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
                || (Guid.TryParse(a, out var ga) && Guid.TryParse(b, out var gb) && ga == gb);
        }
    }
}
