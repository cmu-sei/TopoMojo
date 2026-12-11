// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using TopoMojo.Api.Controllers;
using TopoMojo.Api.Data;
using TopoMojo.Api.Data.Abstractions;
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
        FileUploadOptions fileUploadOptions,
        ITemplateStore templateStore,
        IGamespaceStore gamespaceStore
    )
    {
        private readonly ILogger _logger = logger;
        private readonly IHypervisorService _pod = pod;
        private readonly FileUploadOptions _fileUploadOptions = fileUploadOptions;
        private readonly ITemplateStore _templateStore = templateStore;
        private readonly IGamespaceStore _gamespaceStore = gamespaceStore;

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
        /// Remove every ISO uploaded to a workspace that nothing still uses. A failure on one file
        /// is logged and does not stop the rest.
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

        /// <summary>
        /// The files of a scope that nothing still uses. An ISO is in use while a template outside
        /// the scope points at it (Link copies the parent's ISO, and Unlink keeps it) or an active
        /// gamespace's workspace has a template that does. Skipped files are logged.
        /// </summary>
        public async Task<string[]> FindUnused(string scope, IEnumerable<string> files)
        {
            if (!IsScope(scope))
                return [];

            List<string> unused = [];

            foreach (var file in files)
            {
                string path = $"{scope}/{file}";
                Template[] templates;
                Gamespace[] gamespaces;

                try
                {
                    templates = (await _templateStore.FindByIso(path))
                        .Where(t => !string.Equals(t.WorkspaceId, scope, StringComparison.OrdinalIgnoreCase))
                        .ToArray();

                    gamespaces = await _gamespaceStore.FindActiveByIso(path);
                }
                catch (Exception ex)
                {
                    // Can't tell whether it's in use, so keep it.
                    _logger.LogWarning(ex, "Keeping ISO {path}: failed to check its usage", path);
                    continue;
                }

                if (templates.Length > 0 || gamespaces.Length > 0)
                {
                    _logger.LogInformation(
                        "Keeping ISO {path}: used by {templates} template(s) in other workspaces and {gamespaces} active gamespace(s)",
                        path, templates.Length, gamespaces.Length
                    );
                    continue;
                }

                unused.Add(file);
            }

            return [.. unused];
        }

        /// <summary>
        /// Remove the files of a scope that nothing still uses (see <see cref="FindUnused"/>).
        /// A failure on one file is logged and does not stop the rest.
        /// </summary>
        /// <returns>The names of the ISOs that were removed.</returns>
        public async Task<string[]> Delete(string scope, IEnumerable<string> files)
        {
            List<string> removed = [];

            foreach (var file in await FindUnused(scope, files))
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

        // Workspace ids are GUIDs, optionally led by a tenant prefix that need not be hex
        // (letters, digits and underscores all occur), so this checks the shape (a single plain
        // segment, not the all-zero public bin) rather than parsing a Guid.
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
