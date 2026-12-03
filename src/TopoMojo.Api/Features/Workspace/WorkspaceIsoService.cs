// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using TopoMojo.Api.Controllers;
using TopoMojo.Hypervisor;

namespace TopoMojo.Api.Services
{
    /// <summary>
    /// Finds and removes the ISOs that belong to a workspace. Every ISO is stored under the id of
    /// the workspace it was uploaded to, which the hypervisor reports as "{workspaceId}/{file}".
    /// </summary>
    public class WorkspaceIsoService(
        ILogger<WorkspaceIsoService> logger,
        IHypervisorService pod,
        FileUploadOptions fileUploadOptions
    )
    {
        private readonly ILogger _logger = logger;
        private readonly IHypervisorService _pod = pod;
        private readonly FileUploadOptions _fileUploadOptions = fileUploadOptions;

        /// <summary>
        /// Every ISO in the store that sits under a workspace-scoped folder, grouped by the scope
        /// (workspace id) that owns it. The public bin is not workspace-scoped and is left out.
        /// </summary>
        public async Task<Dictionary<string, string[]>> FindAll()
        {
            var options = await _pod.GetAllIsoOptions();

            return (options?.Iso ?? [])
                .Select(Split)
                .Where(x => x.Scope is not null && x.Scope != Guid.Empty.ToString())
                .GroupBy(x => x.Scope, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(x => x.File).ToArray(),
                    StringComparer.OrdinalIgnoreCase
                );
        }

        /// <summary>
        /// Remove every ISO uploaded to a workspace. A failure on one file is logged and does not
        /// stop the rest.
        /// </summary>
        /// <returns>The names of the ISOs that were removed.</returns>
        public async Task<string[]> DeleteAll(string workspaceId)
        {
            if (!IsScope(workspaceId))
                return [];

            // Also lists the public bin; Split keeps only the entries scoped to this workspace.
            var options = await _pod.GetVmIsoOptions(workspaceId);

            var files = (options?.Iso ?? [])
                .Select(Split)
                .Where(x => string.Equals(x.Scope, workspaceId, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.File)
                .ToArray();

            return await Delete(workspaceId, files);
        }

        public async Task<string[]> Delete(string scope, IEnumerable<string> files)
        {
            List<string> removed = [];

            if (!IsScope(scope))
                return [];

            foreach (var file in files)
            {
                try
                {
                    if (await Delete(scope, file))
                        removed.Add(file);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to remove ISO {file} of workspace {id}", file, scope);
                }
            }

            return [.. removed];
        }

        private async Task<bool> Delete(string scope, string file)
        {
            if (_fileUploadOptions.UseDatastoreApi)
            {
                await _pod.DeleteFileFromDatastore(_pod.GetIsoDatastorePath(scope, file));
                return true;
            }

            string path = FileController.ResolveExistingIsoPath(
                _fileUploadOptions.IsoRoot,
                _pod.GetIsoStorePathCandidates(scope, file)
            );

            if (path is null)
                return false;

            File.Delete(path);
            return true;
        }

        // Workspace ids are GUIDs, optionally led by a tenant prefix that need not be hex (letters,
        // digits and underscores all occur), so this
        // checks the shape (a single plain segment, not the all-zero public bin) rather than
        // parsing a Guid.
        private static bool IsScope(string id)
            => !string.IsNullOrEmpty(id)
            && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && !id.All(c => c is '0' or '-');

        private static (string Scope, string File) Split(string display)
        {
            var parts = display?.Split('/', StringSplitOptions.RemoveEmptyEntries);

            // A name that isn't exactly "{scope}/{file}", or whose scope isn't a workspace-shaped
            // id, isn't ours to touch.
            return parts is { Length: 2 }
                && IsScope(parts[0])
                && parts[1] is not ("." or "..")
                && !parts[1].Contains('\\')
                    ? (parts[0], parts[1])
                    : (null, null);
        }
    }
}
