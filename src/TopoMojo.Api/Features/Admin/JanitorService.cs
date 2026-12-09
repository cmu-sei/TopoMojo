// Copyright 2025 Carnegie Mellon University.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root.

using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Data.Abstractions;
using TopoMojo.Api.Extensions;
using TopoMojo.Hypervisor;
using TopoMojo.Api.Models;

namespace TopoMojo.Api.Services
{
    public class JanitorService(
        ILogger<JanitorService> logger,
        CoreOptions options,
        IHypervisorService pod,
        IWorkspaceStore workspaceStore,
        IGamespaceStore gamespaceStore,
        FileUploadOptions fileUploadOptions,
        WorkspaceIsoService isoService
        )
    {
        private readonly ILogger _logger = logger;
        private readonly CoreOptions _options = options;
        private readonly IHypervisorService _pod = pod;
        private readonly IWorkspaceStore _workspaceStore = workspaceStore;
        private readonly IGamespaceStore _gamespaceStore = gamespaceStore;
        private readonly FileUploadOptions _fileUploadOptions = fileUploadOptions;
        private readonly WorkspaceIsoService _isoService = isoService;

        public async Task EndExpired()
        {
            var ts = DateTimeOffset.UtcNow;

            var unended = await _gamespaceStore.List()
                .Where(g => g.EndTime <= DateTimeOffset.MinValue)
                .ToListAsync()
            ;

            var expired = unended
                .Where(g =>
                    g.ExpirationTime.AddMinutes(g.CleanupGraceMinutes) < ts
                )
                .ToArray()
            ;

            foreach (var gs in expired)
                gs.EndTime = gs.ExpirationTime;

            await _gamespaceStore.Update(expired);
        }

        public async Task CleanupEndedGamespaces()
        {
            var ts = DateTimeOffset.UtcNow;

            var ended = await _gamespaceStore.List()
                .Where(g => g.EndTime > DateTimeOffset.MinValue && !g.Cleaned)
                .ToListAsync()
            ;

            foreach (var gs in ended)
            {
                try
                {
                    _logger.LogInformation("Cleaning ended gamespace {id}", gs.Id);

                    await _pod.DeleteAll(gs.Id);

                    gs.Cleaned = true;

                    await _gamespaceStore.Update(gs);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to clean gamespace {id}", gs.Id);
                }
            }
        }

        public async Task<JanitorReport[]> CleanupInactiveWorkspaces(JanitorOptions options)
        {
            return await CleanupWorkspaces(
                "InactiveWorkspace",
                options.InactiveWorkspaceExpiration,
                true,
                options.DryRun
            );
        }

        public async Task<JanitorReport[]> CleanupUnpublishedWorkspaces(JanitorOptions options)
        {
            return await CleanupWorkspaces(
                "UnpublishedWorkspace",
                options.UnpublishedWorkspaceTimeout,
                false,
                options.DryRun
            );
        }

        private async Task<JanitorReport[]> CleanupWorkspaces(
            string reason,
            string expiration,
            bool published,
            bool dryrun
        )
        {
            // Force dry-run pending further thought
            dryrun = true;

            var items = new List<JanitorReport>();

            var workspaces = (await _workspaceStore.DeleteStale(
                expiration.ToDatePast(),
                published,
                dryrun
            )).ToList();

            if (!dryrun)
            {
                await RemoveVms(workspaces
                    .Select(w => w.Id)
                    .ToArray()
                );
            }

            // Load full workspace details with workers and templates to get owner and VM count
            var workspaceIds = workspaces.Select(w => w.Id).ToArray();
            var workspacesWithDetails = await _workspaceStore.List()
                .Where(w => workspaceIds.Contains(w.Id))
                .Include(w => w.Workers)
                .Include(w => w.Templates)
                .ToListAsync();

            return workspaces.Select(g =>
            {
                var details = workspacesWithDetails.FirstOrDefault(w => w.Id == g.Id);
                var owner = details?.Workers.FirstOrDefault(w => w.CanManage);

                return new JanitorReport
                {
                    Reason = reason,
                    Id = g.Id,
                    Name = g.Name,
                    Age = g.LastActivity,
                    OwnerName = owner?.SubjectName ?? "Unknown",
                    VmCount = details?.Templates.Count ?? 0
                };
            }).ToArray();
        }

        public async Task<JanitorReport[]> CleanupIdleWorkspaceVms(JanitorOptions options)
        {
            DateTimeOffset keepAliveDate = options.IdleWorkspaceVmsExpiration.ToDatePast();
            DateTimeOffset previousWindow = keepAliveDate.AddSeconds(
                -options.IdleWorkspaceVmsExpiration.ToSeconds()
            );

            var workspaces = await _workspaceStore.List()
                .Include(w => w.Workers)
                .Include(w => w.Templates)
                .Where(w =>
                    w.LastActivity > previousWindow
                    && w.LastActivity < keepAliveDate
                )
                .ToArrayAsync();

            if (!options.DryRun)
            {
                await RemoveVms(workspaces
                    .Select(w => w.Id)
                    .ToArray()
                );
            }

            return workspaces.Select(g =>
            {
                var owner = g.Workers.FirstOrDefault(w => w.CanManage);

                return new JanitorReport
                {
                    Reason = "IdleWorkspaceVms",
                    Id = g.Id,
                    Name = g.Name,
                    Age = g.LastActivity,
                    OwnerName = owner?.SubjectName ?? "Unknown",
                    VmCount = g.Templates.Count
                };
            }).ToArray();
        }

        private async Task RemoveVms(string[] ids)
        {
            await Task.WhenAll(
                ids.Select(_pod.DeleteAll)
            );
        }

        public async Task<JanitorReport[]> Cleanup(JanitorOptions options = null)
        {
            var result = new List<JanitorReport>();

            var opt = options ?? _options.Expirations;

            result.AddRange(await CleanupIdleWorkspaceVms(opt));

            result.AddRange(await CleanupUnpublishedWorkspaces(opt));

            result.AddRange(await CleanupInactiveWorkspaces(opt));

            result.AddRange(await CleanupOrphanedDocuments(opt));

            result.AddRange(await CleanupOrphanedIsos(opt));

            return [.. result];
        }

        /// <summary>
        /// Remove workspace documents and image directories left in DocRoot by workspaces that no
        /// longer exist. Only entries named like a workspace id are considered; anything else in
        /// DocRoot is left alone.
        /// </summary>
        public async Task<JanitorReport[]> CleanupOrphanedDocuments(JanitorOptions options)
        {
            string docRoot = _fileUploadOptions.DocRoot;

            // Enumerate before reading workspace ids. A workspace's files are only written after
            // its row exists, so files for a workspace created mid-sweep are never taken as orphans.
            DocumentEntry[] entries;
            try
            {
                entries = WorkspaceDocuments.FindEntries(docRoot, _options.Tenant);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to list documents in {path}", docRoot);
                return [];
            }

            if (entries.Length == 0)
                return [];

            var ids = (await _workspaceStore.List().Select(w => w.Id).ToArrayAsync())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var reports = new List<JanitorReport>();

            foreach (var orphan in entries.Where(e => !ids.Contains(e.Id)).GroupBy(e => e.Id))
            {
                var removed = new List<DocumentEntry>();

                foreach (var entry in orphan)
                {
                    if (options.DryRun)
                    {
                        removed.Add(entry);
                        continue;
                    }

                    try
                    {
                        WorkspaceDocuments.Delete(entry);
                        removed.Add(entry);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to remove orphaned document {path}", entry.Path);
                    }
                }

                if (removed.Count == 0)
                    continue;

                if (!options.DryRun)
                    _logger.LogInformation("Removed orphaned documents of workspace {id}", orphan.Key);

                reports.Add(new JanitorReport
                {
                    Reason = "OrphanedDocument",
                    Id = orphan.Key,
                    Name = string.Join(", ", removed.Select(e => e.Name)),
                    Age = removed.Max(e => e.LastWriteUtc),
                    OwnerName = "Unknown",
                    VmCount = 0
                });
            }

            return [.. reports];
        }

        /// <summary>
        /// Remove ISOs left in the ISO store by workspaces that no longer exist. Only folders (or
        /// filename prefixes) shaped like one of this instance's workspace ids are considered; the
        /// public bin and anything else in the store is left alone.
        /// </summary>
        public async Task<JanitorReport[]> CleanupOrphanedIsos(JanitorOptions options)
        {
            // Enumerate before reading workspace ids, as the document sweep does, so the ISOs of
            // a workspace created mid-sweep are never taken as orphans.
            Dictionary<string, string[]> found;
            try
            {
                found = await _isoService.FindAll();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to list ISOs");
                return [];
            }

            var candidates = found
                .Where(x => x.Key.Length == 32 && WorkspaceDocuments.IsWorkspaceId(x.Key, _options.Tenant))
                .ToArray();

            if (candidates.Length == 0)
                return [];

            var ids = (await _workspaceStore.List().Select(w => w.Id).ToArrayAsync())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // With no workspaces at all, every ISO folder looks orphaned. That is what a restored
            // or not-yet-migrated database looks like too, so a live run does nothing then. A dry
            // run still reports, so an admin can see what is there.
            if (ids.Count == 0 && !options.DryRun)
            {
                _logger.LogWarning("Skipping orphaned ISO sweep: no workspaces found");
                return [];
            }

            var reports = new List<JanitorReport>();

            foreach (var (scope, files) in candidates.Where(x => !ids.Contains(x.Key)))
            {
                var removed = options.DryRun
                    ? await _isoService.FindUnused(scope, files)
                    : await _isoService.Delete(scope, files);

                if (removed.Length == 0)
                    continue;

                if (!options.DryRun)
                    _logger.LogInformation("Removed orphaned ISOs of workspace {id}", scope);

                reports.Add(new JanitorReport
                {
                    Reason = "OrphanedIso",
                    Id = scope,
                    Name = string.Join(", ", removed),
                    Age = DateTimeOffset.UtcNow,
                    OwnerName = "Unknown",
                    VmCount = 0
                });
            }

            return [.. reports];
        }

        public Task CleanupStaleTempFiles()
        {
            if (!_fileUploadOptions.UseDatastoreApi || string.IsNullOrEmpty(_fileUploadOptions.TempRoot))
                return Task.CompletedTask;

            try
            {
                if (!Directory.Exists(_fileUploadOptions.TempRoot))
                    return Task.CompletedTask;

                var cutoff = DateTimeOffset.UtcNow.AddHours(-_fileUploadOptions.TempFileExpirationHours);
                var deletedCount = 0;

                foreach (var file in Directory.GetFiles(_fileUploadOptions.TempRoot, "*.*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var fileInfo = new FileInfo(file);
                        if (fileInfo.LastWriteTimeUtc < cutoff)
                        {
                            File.Delete(file);
                            deletedCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to delete stale temp file: {file}", file);
                    }
                }

                if (deletedCount > 0)
                    _logger.LogInformation("Cleaned up {count} stale temp files from {path}", deletedCount, _fileUploadOptions.TempRoot);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to cleanup temp files in {path}", _fileUploadOptions.TempRoot);
            }

            return Task.CompletedTask;
        }

    }

}
