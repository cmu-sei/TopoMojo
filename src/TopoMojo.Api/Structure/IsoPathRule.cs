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
        /// Whether a <c>..</c> segment appears in <paramref name="path"/>, or in what the hypervisor keeps of it:
        /// backslashes count as slashes, and a <c>[datastore]</c> name and everything before it are dropped.
        /// </summary>
        public static bool HasParentSegment(string path)
        {
            int open = path.IndexOf('[');
            int close = path.IndexOf(']');
            string kept = open >= 0 && close > open ? path[(close + 1)..] : path;

            return IsParentIn(path) || IsParentIn(kept);
        }

        private static bool IsParentIn(string path) =>
            path.Split('/', '\\').Any(segment => segment.Trim() == "..");

        /// <summary>
        /// Whether filling in a path's transforms (<c>##name##</c>) moved it elsewhere: it gained a datastore
        /// (<c>[</c>), a backslash, a leading <c>/</c> or a <c>..</c> segment; or, when its first folder held no
        /// transform, it now names a different first folder; or, when a transform fills in the folder, that
        /// folder isn't <paramref name="workspaceId"/>'s or the public folder.
        /// </summary>
        public static bool ExpansionMoves(string raw, string expanded, string workspaceId)
        {
            if (string.IsNullOrEmpty(expanded) || expanded == raw)
                return false;

            int slash = raw.IndexOf('/');
            bool fixedFolder = slash > 0 && !raw[..slash].Contains("##");

            return Count(expanded, '[') > Count(raw, '[')
                || Count(expanded, '\\') > Count(raw, '\\')
                || (expanded.StartsWith('/') && !raw.StartsWith('/'))
                || (HasParentSegment(expanded) && !HasParentSegment(raw))
                || (fixedFolder && !expanded.StartsWith(raw[..(slash + 1)]))
                || (!fixedFolder && !IsInFolder(expanded, workspaceId));
        }

        private static int Count(string value, char c) => value.Count(x => x == c);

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
