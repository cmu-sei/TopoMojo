// Copyright 2025 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Text.Json;
using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TopoMojo.Api.Data.Abstractions;
using TopoMojo.Api.Exceptions;
using TopoMojo.Api.Extensions;
using TopoMojo.Api.Models;
using TopoMojo.Hypervisor;

namespace TopoMojo.Api.Services
{
    public class WorkspaceService(
        IWorkspaceStore workspaceStore,
        IGamespaceStore gamespaceStore,
        IHypervisorService podService,
        IMemoryCache localCache,
        ILogger<WorkspaceService> logger,
        IMapper mapper,
        CoreOptions options,
        WorkspaceIsoService isoService
        ) : BaseService(logger, mapper, options)
    {
        private readonly IWorkspaceStore _store = workspaceStore;
        private readonly IGamespaceStore _gamespaceStore = gamespaceStore;
        private readonly IHypervisorService _pod = podService;
        private readonly IMemoryCache _cache = localCache;
        private const string CapacityCacheKey = "hypervisor:capacity";
        private static readonly SemaphoreSlim CapacityLock = new(1, 1);
        private readonly WorkspaceIsoService _isoService = isoService;

        /// <summary>
        /// List workspace summaries.
        /// </summary>
        /// <returns>Array of WorkspaceSummary</returns>
        public async Task<WorkspaceSummary[]> List(WorkspaceSearch search, string subjectId, bool sudo, CancellationToken ct = default)
        {
            WorkspaceSummary[] result;

            // refine to just requested audience
            if (search.WantsAudience)
                search.Scope = search.Audience;
            else
                search.Scope += " " + CoreOptions.DefaultUserScope;

            var q = _store.List(search.Term);

            // if not admin
            if (!sudo && search.WantsManaged)
                q = q.Where(p => p.Workers.Any(w => w.SubjectId == subjectId));

            if (sudo || search.WantsManaged)
            {
                if (search.WantsManaged)
                    q = q.Where(p => p.Workers.Any(w => w.SubjectId == subjectId));

                q = search.Sort == "age"
                    ? q.OrderByDescending(w => w.WhenCreated)
                    : q.OrderBy(w => w.Name)
                ;

                if (search.Skip > 0)
                    q = q.Skip(search.Skip);

                if (search.Take > 0)
                    q = q.Take(search.Take);

                result = Mapper.Map<WorkspaceSummary[]>(
                    await q.ToArrayAsync(ct)
                );
            }
            else
            {
                // ugly local audience compare

                result = Mapper.Map<WorkspaceSummary[]>(
                    await q.ToArrayAsync(ct)
                );

                var tmp = result.AsQueryable().Where(w => w.Audience.HasAnyToken(search.Scope));

                tmp = search.Sort == "age"
                    ? tmp.OrderByDescending(w => w.WhenCreated)
                    : tmp.OrderBy(w => w.Name)
                ;

                if (search.Skip > 0)
                    tmp = tmp.Skip(search.Skip);

                if (search.Take > 0)
                    tmp = tmp.Take(search.Take);

                result = [.. tmp];
            }

            // fill document text if requested
            if (search.WantsDoc)
                foreach (var ws in result)
                    ws.Text = await LoadMarkdown(ws.Id, search.WantsPartialDoc);

            return result;

        }

        /// <summary>
        /// Lists workspaces with template detail.  This should only be exposed to priviledged users.
        /// </summary>
        /// <returns>Array of Workspaces</returns>
        public async Task<Workspace[]> ListDetail(Search search, CancellationToken ct = default)
        {
            var q = _store.List(search.Term);

            q = q.Include(t => t.Templates)
                    .Include(t => t.Workers)
            ;

            q = search.Sort == "age"
                ? q.OrderByDescending(w => w.WhenCreated)
                : q.OrderBy(w => w.Name);

            if (search.Skip > 0)
                q = q.Skip(search.Skip);

            if (search.Take > 0)
                q = q.Take(search.Take);

            return Mapper.Map<Workspace[]>(
                await q.ToArrayAsync(ct)
            );
        }

        public async Task<bool> CheckWorkspaceLimit(string id)
        {
            return await _store.CheckUserWorkspaceLimit(id);
        }

        public async Task<Workspace> Load(string id)
        {
            Data.Workspace entity = await _store.Load(id);

            return Mapper.Map<Workspace>(entity);
        }

        /// <summary>
        /// Create a new workspace
        /// </summary>
        /// <param name="model"></param>
        /// <param name="subjectId"></param>
        /// <param name="subjectName"></param>
        /// <param name="sudo"></param>
        /// <param name="admin">An administrator's challenge may name ISOs in any folder.</param>
        /// <returns>Workspace</returns>
        public async Task<Workspace> Create(NewWorkspace model, string subjectId, string subjectName, bool sudo = false, bool admin = false)
        {
            var workspace = Mapper.Map<Data.Workspace>(model);

            if (!sudo)
            {
                workspace.TemplateLimit = CoreOptions.DefaultTemplateLimit;
                workspace.TemplateScope = "";
            }

            workspace.Id = string.Concat(
                CoreOptions.Tenant,
                Guid.NewGuid().ToString("n").AsSpan(CoreOptions.Tenant.Length)
            );
            workspace.WhenCreated = DateTimeOffset.UtcNow;
            workspace.LastActivity = DateTimeOffset.UtcNow;

            if (workspace.Name.IsEmpty())
                workspace.Name = "Workspace Title";

            if (workspace.TemplateLimit == 0)
                workspace.TemplateLimit = CoreOptions.DefaultTemplateLimit;

            // unless the caller is an administrator, a new workspace's challenge may name ISOs only in the
            // public folder (its own folder is empty)
            if (!admin && IsoFiles(ReadChallenge(workspace.Challenge)).Any(file => !IsoPathRule.IsInFolder(file, workspace.Id)))
                throw new ActionForbidden();

            workspace.Workers.Add(new Data.Worker
            {
                SubjectId = subjectId,
                SubjectName = subjectName,
                Permission = Permission.Manager
            });

            workspace = await _store.Create(workspace);

            // TODO: consider handling document here

            return Mapper.Map<Workspace>(workspace);
        }

        public async Task<Workspace> Clone(string id, User actor)
        {
            return Mapper.Map<Workspace>(
                await _store.Clone(id, CoreOptions.Tenant, actor.Id, actor.Name)
            );
        }

        /// <summary>
        /// Update an existing workspace.
        /// </summary>
        /// <param name="model"></param>
        /// <returns></returns>
        public async Task<Workspace> Update(RestrictedChangedWorkspace model)
        {
            var entity = await _store.Retrieve(model.Id);

            Mapper.Map(model, entity);

            await _store.Update(entity);

            return Mapper.Map<Workspace>(entity);
        }

        /// <summary>
        /// Update an existing workspace (privileged).
        /// </summary>
        /// <param name="model"></param>
        /// <returns></returns>
        public async Task<Workspace> Update(ChangedWorkspace model)
        {
            var entity = await _store.Retrieve(model.Id);

            Mapper.Map(model, entity);

            await _store.Update(entity);

            return Mapper.Map<Workspace>(entity);
        }

        public async Task<ChallengeSpec> GetChallenge(string id)
        {
            var entity = await _store.Retrieve(id);

            ChallengeSpec spec = string.IsNullOrEmpty(entity.Challenge)
                ? new()
                : JsonSerializer.Deserialize<ChallengeSpec>(entity.Challenge, JsonOptions)
            ;

            return spec;
        }

        private async Task<string> LoadMarkdown(string id, bool aboveCut)
        {
            string path = Path.Combine(
                CoreOptions.DocPath,
                id
            ) + ".md";

            string text = id.NotEmpty() && File.Exists(path)
                ? await File.ReadAllTextAsync(path)
                : string.Empty
            ;

            return aboveCut
                ? text.Split(AppConstants.MarkdownCutLine).First()
                : text
            ;
        }

        /// <summary>
        /// Update a workspace's challenge. Unless <paramref name="sudo"/>, a new ISO path must be in the
        /// workspace's folder or the public folder.
        /// </summary>
        public async Task UpdateChallenge(string id, ChallengeSpec spec, bool sudo = false)
        {
            var entity = await _store.Retrieve(id);

            if (!sudo)
            {
                var stored = IsoFiles(ReadChallenge(entity.Challenge));

                if (IsoFiles(spec).Except(stored).Any(file => !IsoPathRule.IsInFolder(file, id)))
                    throw new ActionForbidden();
            }

            foreach (var variant in spec.Variants)
            {
                // the first question set in a variant can't have a prerequisite weight
                var firstSection = variant.Sections.FirstOrDefault();
                firstSection.PreReqPrevSection = 0;
                firstSection.PreReqTotal = 0;

                foreach (var section in variant.Sections)
                {
                    // return section names to null if they're blank/empty
                    section.Name = string.IsNullOrWhiteSpace(section.Name) ? null : section.Name.Trim();
                }
            }

            entity.Challenge = JsonSerializer.Serialize(spec, JsonOptions);
            await _store.Update(entity);
        }

        /// <summary>
        /// The challenge spec <paramref name="json"/> holds, or null when it is empty or isn't a spec (it then
        /// names no ISO, and nothing can deploy from it).
        /// </summary>
        private ChallengeSpec ReadChallenge(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                return JsonSerializer.Deserialize<ChallengeSpec>(json, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string[] IsoFiles(ChallengeSpec spec)
        {
            return [.. (spec?.Variants ?? [])
                .Select(v => v?.Iso?.File)
                .Append(spec?.Challenge?.Iso?.File)
                .Where(f => f.NotEmpty())];
        }

        /// <summary>
        /// Delete a workspace
        /// </summary>
        /// <param name="id"></param>
        /// <returns>Workspace</returns>
        public async Task<Workspace> Delete(string id)
        {
            var entity = await _store.Retrieve(id);

            await _pod.DeleteAll(id);

            await _store.DeleteWithTemplates(id, async templates =>
            {

                var disktasks = Mapper.Map<ConvergedTemplate[]>(templates)
                    .Select(ct => _pod.DeleteDisks(ct.ToVirtualTemplate("", _pod.GuestSettingSeparators)))
                    .ToArray()
                ;

                await Task.WhenAll(disktasks);

            });

            // The row is already gone, so a failure here shouldn't fail the request;
            // the Janitor's orphaned-document and orphaned-ISO sweeps reclaim anything left behind.
            try
            {
                WorkspaceDocuments.Remove(CoreOptions.DocPath, entity.Id);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to remove document files of deleted workspace {id}", entity.Id);
            }

            try
            {
                await _isoService.DeleteAll(entity.Id);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to remove ISOs of deleted workspace {id}", entity.Id);
            }

            return Mapper.Map<Workspace>(entity);
        }

        /// <summary>
        /// Determine if subject can edit workspace.
        /// </summary>
        /// <param name="id"></param>
        /// <param name="subjectId"></param>
        /// <returns></returns>
        public async Task<bool> CanEdit(string id, string subjectId)
        {
            return await _store.CanEdit(id, subjectId);
        }

        /// <summary>
        /// Determine if subject can manage workspace.
        /// </summary>
        /// <param name="id"></param>
        /// <param name="subjectId"></param>
        /// <returns></returns>
        public async Task<bool> CanManage(string id, string subjectId)
        {
            return await _store.CanManage(id, subjectId);
        }

        /// <summary>
        /// Generate a new invitation code for a workspace.
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<JoinCode> Invite(string id)
        {
            var workspace = await _store.Retrieve(id);

            workspace.ShareCode = Guid.NewGuid().ToString("N");

            await _store.Update(workspace);

            return Mapper.Map<JoinCode>(workspace);
        }

        public async Task<TemplateSummary[]> GetScopedTemplates(string id, string actor_scope)
        {
            var workspace = await _store.Retrieve(id);

            string scope = $"{workspace.TemplateScope} {actor_scope}";

            if (scope.IsEmpty())
                return [];

            var templates = (await _store.ListScopedTemplates().ToArrayAsync())
                .Where(t => t.Audience.HasAnyToken(scope))
                .ToArray()
            ;

            return Mapper.Map<TemplateSummary[]>(templates);

        }

        /// <summary>
        /// Redeem an invitation code to join user to workspace.
        /// </summary>
        /// <param name="code"></param>
        /// <param name="subjectId"></param>
        /// <param name="subjectName"></param>
        /// <returns></returns>
        public async Task<WorkspaceSummary> Enlist(string code, string subjectId, string subjectName)
        {
            var workspace = await _store.LoadFromInvitation(code)
                ?? throw new ResourceNotFound();

            if (!workspace.Workers.Where(m => m.SubjectId == subjectId).Any())
            {
                workspace.Workers.Add(new Data.Worker
                {
                    SubjectId = subjectId,
                    SubjectName = subjectName,
                    Permission = workspace.Workers.Count > 0
                        ? Permission.Editor
                        : Permission.Manager
                });

                await _store.Update(workspace);
            }

            return Mapper.Map<WorkspaceSummary>(workspace);
        }

        /// <summary>
        /// Remove a worker from a workspace.
        /// </summary>
        /// <param name="id"></param>
        /// <param name="subjectId"></param>
        /// <param name="sudo"></param>
        /// <returns></returns>
        public async Task Delist(string id, string subjectId, bool sudo)
        {
            var workspace = await _store.Load(id);

            var member = workspace.Workers
                .Where(p => p.SubjectId == subjectId)
                .SingleOrDefault();

            if (member == null)
                return;

            int managers = workspace.Workers
                .Count(w => w.Permission.HasFlag(Permission.Manager));

            // Only admins can remove the last remaining workspace manager
            if (!sudo
                && member.CanManage
                && managers == 1)
                throw new ActionForbidden();

            workspace.Workers.Remove(member);

            await _store.Update(workspace);
        }

        /// <summary>
        /// Retrieve existing gamestates for a workspace.
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<WorkspaceStats> GetStats(string id)
        {
            var workspace = await _store.Retrieve(id);

            int activeGameCount = await _store.CheckGamespaceCount(id);

            return new WorkspaceStats
            {
                Id = id,
                LastActivity = workspace.LastActivity,
                LaunchCount = workspace.LaunchCount,
                ActiveGamespaceCount = activeGameCount
            };
        }

        /// <summary>
        /// Estimate how many more gamespaces of a workspace the hypervisor has room for.
        /// Hypervisor figures are cached for Core:CapacityCacheSeconds so a busy
        /// facilitator page does not query the hypervisor on every load.
        /// </summary>
        /// <param name="id">Workspace Id</param>
        /// <param name="request"></param>
        /// <param name="includeNodes">Admin view: include per-host and cluster-wide figures</param>
        /// <returns></returns>
        public async Task<WorkspaceCapacity> GetCapacity(string id, WorkspaceCapacityRequest request, bool includeNodes)
        {
            var workspace = await _store.LoadWithParents(id);

            var spec = string.IsNullOrEmpty(workspace.Challenge)
                ? new ChallengeSpec()
                : JsonSerializer.Deserialize<ChallengeSpec>(workspace.Challenge, JsonOptions);

            var demand = CapacityCalculator.Demand(
                Mapper.Map<ConvergedTemplate[]>(workspace.Templates),
                request.Players,
                CoreOptions.ReplicaLimit,
                spec.Variants.Count
            );

            var capacity = await GetHypervisorCapacity();

            var result = CapacityCalculator.Fit(
                demand,
                capacity,
                request.Count,
                CoreOptions.CapacityHeadroomPercent,
                workspace.HostAffinity
            );

            result.WorkspaceId = id;

            if (includeNodes)
            {
                result.Nodes = capacity.Nodes;
            }
            else
            {
                CapacityCalculator.WithoutClusterTotals(result);
            }

            return result;
        }

        /// <summary>
        /// Current hypervisor figures, cached for Core:CapacityCacheSeconds. Concurrent
        /// callers share one read, and a failed or partial read is not cached.
        /// </summary>
        /// <returns></returns>
        public async Task<HypervisorCapacity> GetHypervisorCapacity()
        {
            if (_cache.TryGetValue(CapacityCacheKey, out HypervisorCapacity cached))
                return cached;

            await CapacityLock.WaitAsync();

            try
            {
                // another caller may have filled the cache while this one waited
                if (_cache.TryGetValue(CapacityCacheKey, out cached))
                    return cached;

                var capacity = await _pod.GetCapacity();

                if (!capacity.Partial)
                {
                    _cache.Set(
                        CapacityCacheKey,
                        capacity,
                        TimeSpan.FromSeconds(Math.Max(CoreOptions.CapacityCacheSeconds, 1)));
                }

                return capacity;
            }
            finally
            {
                CapacityLock.Release();
            }
        }

        /// <summary>
        /// Delete all existing gamespaces of a workspace.
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<GameState[]> KillGames(string id)
        {
            var gamespaces = await _store.LoadActiveGamespaces(id);

            foreach (var gamespace in gamespaces)
            {
                await _pod.DeleteAll(gamespace.Id);

                await _gamespaceStore.Delete(gamespace.Id);
            }

            return Mapper.Map<GameState[]>(
                Mapper.Map<GameStateSummary[]>(gamespaces)
            );
        }
    }
}
