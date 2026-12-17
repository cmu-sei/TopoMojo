// Copyright 2025 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using AutoMapper;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Data.Abstractions;
using TopoMojo.Api.Exceptions;
using TopoMojo.Api.Extensions;
using TopoMojo.Hypervisor;
using TopoMojo.Api.Models;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TopoMojo.Api.Services
{
    public partial class TemplateService(
        ITemplateStore templateStore,
        IHypervisorService podService,
        ILogger<TemplateService> logger,
        IMapper mapper,
        CoreOptions options
        ) : BaseService(logger, mapper, options)
    {
        private readonly ITemplateStore _store = templateStore;
        private readonly IHypervisorService _pod = podService;

        public async Task<TemplateSummary[]> List(TemplateSearch search, bool sudo, CancellationToken ct = default)
        {
            var q = _store.List(search.Term)
                .Include(t => t.Workspace)
                .Include(t => t.Parent)
                as IQueryable<Data.Template>
            ;

            if (sudo && search.ParentId.NotEmpty())
                q = q.Where(t => t.ParentId == search.ParentId);

            if (!sudo || search.WantsPublished)
                q = q.Where(t => t.IsPublished);

            q = q.OrderBy(t => t.Name);

            if (search.Skip > 0)
                q = q.Skip(search.Skip);

            if (search.Take > 0)
                q = q.Take(search.Take);

            return await Mapper.ProjectTo<TemplateSummary>(q)
                .ToArrayAsync(ct)
            ;
        }

        public async Task<TemplateSummary[]> ListSiblings(string id, bool published)
        {
            var entity = await _store.Load(id);

            if (entity.Parent is null)
                return [];

            var list = await Mapper.ProjectTo<TemplateSummary>(
                _store.List().Where(t => t.ParentId == entity.ParentId)
            ).ToArrayAsync();

            var query = list.Where(t => t.Id != id);

            if (published)
            {
                query = query.Where(t =>
                    t.IsPublished ||
                    t.Audience.HasAnyToken(entity.Workspace?.TemplateScope)
                );
            }

            return query.ToArray();
        }

        public async Task<Template> Load(string id)
        {
            var template = await _store.Retrieve(id);

            return Mapper.Map<Template>(template);
        }

        internal async Task<bool> CanEdit(string id, string actorId)
        {
            return await _store.DbContext.Templates
                .Where(t => t.Id == id)
                .SelectMany(t => t.Workspace.Workers)
                .AnyAsync(w => w.SubjectId == actorId);
        }

        internal async Task<bool> HasValidAudience(string tid, string wid, string actor_scope)
        {
            var entity = await _store.Retrieve(tid);
            var workspace = wid is null ? null : await _store.DbContext.Workspaces.FindAsync(wid);
            string scope = $"{workspace?.TemplateScope} {actor_scope}";
            return entity.IsPublished || entity.Audience.HasAnyToken(scope);
        }

        /// <summary>
        /// Whether <paramref name="parentId"/> is the template's current parent, or a template that could be
        /// linked into the template's workspace (published, or its audience matches the workspace's template
        /// scope or <paramref name="actorScope"/>).
        /// </summary>
        internal async Task<bool> IsParentOrLinkable(string templateId, string parentId, string actorScope)
        {
            var entity = await _store.Retrieve(templateId);

            if (entity is null || parentId is null)
                return false;

            if (entity.ParentId == parentId)
                return true;

            return await _store.Retrieve(parentId) is not null
                && await HasValidAudience(parentId, entity.WorkspaceId, actorScope);
        }

        internal async Task<string> WorkspaceIdOf(string templateId)
        {
            return (await _store.Retrieve(templateId))?.WorkspaceId;
        }

        public async Task<TemplateDetail> LoadDetail(string id)
        {
            var template = await _store.Retrieve(id, q => q.Include(t => t.Parent));

            return Mapper.Map<TemplateDetail>(template);
        }

        /// <summary>
        /// Rejects a Detail that every later TemplateUtility load would choke on, so it fails here
        /// with a 400 instead of breaking deploy, clone, unlink and export.
        /// </summary>
        internal static void ValidateDetail(string detail)
        {
            if (!detail.NotEmpty())
                return;

            VmTemplate template;

            try
            {
                template = new TemplateUtility(detail).AsTemplate();
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new ArgumentException($"Detail is not a valid template: {ex.Message}", nameof(detail), ex);
            }

            if (template is null)
                throw new ArgumentException("Detail is not a valid template.", nameof(detail));

            if (template.Firmware.NotEmpty()
                && !template.Firmware.Trim().Equals("bios", StringComparison.OrdinalIgnoreCase)
                && !template.Firmware.Trim().Equals("efi", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Firmware must be 'bios' or 'efi'.", nameof(detail));
        }

        public async Task<TemplateDetail> Create(NewTemplateDetail model)
        {
            ValidateDetail(model.Detail);
            model.Detail = new TemplateUtility(model.Detail, model.Name).ToString();

            var t = Mapper.Map<Data.Template>(model);

            await _store.Create(t);

            return Mapper.Map<TemplateDetail>(t);
        }

        public async Task<TemplateDetail> Configure(ChangedTemplateDetail template)
        {
            ValidateDetail(template.Detail);

            var entity = await _store.Retrieve(template.Id);

            Mapper.Map(template, entity);

            await _store.Update(entity);

            return Mapper.Map<TemplateDetail>(entity);
        }

        public async Task<TemplateDetail> Clone(TemplateClone model)
        {
            var entity = await _store.DbContext.Templates
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == model.Id)
            ;

            string suffix = "-CLONE";
            var match = NameVersionRegex().Match(entity.Name);
            if (match.Success && int.TryParse(match.Groups[1].ValueSpan, out int version))
            {
                suffix = $"v{version + 1}";
                entity.Name = entity.Name[0..match.Index];
            }

            entity.ParentId = entity.Id;
            entity.IsLinked = false;
            entity.Id = Guid.NewGuid().ToString("n");
            entity.Name = model.Name ?? $"{entity.Name}{suffix}";
            entity.IsPublished = false;
            entity.Detail = LocalizeClonedDetail(entity.Detail, entity.WorkspaceId, entity.Id);

            await _store.Create(entity);

            return Mapper.Map<TemplateDetail>(entity);
        }

        /// <summary>
        /// Gives a clone its own disks, copied from the original's on Initialize, the way a
        /// workspace clone does. Otherwise the clone saves into the original's disk (vSphere) or
        /// template vm (Proxmox). Stock templates have no workspace, so their copies go in the
        /// all-zeros folder with the other stock disks.
        /// </summary>
        public static string LocalizeClonedDetail(string detail, string workspaceId, string cloneId)
        {
            // a linked template has no detail of its own to copy
            if (string.IsNullOrEmpty(detail))
                return detail;

            TemplateUtility tu = new(detail);
            tu.LocalizeDiskPaths(workspaceId ?? Guid.Empty.ToString(), cloneId);
            return tu.ToString();
        }

        /// <summary>
        /// Update a template. Unless <paramref name="sudo"/>, a changed ISO path must be in the template's
        /// workspace folder or the public folder.
        /// </summary>
        public async Task<Template> Update(ChangedTemplate template, bool sudo = false)
        {
            var entity = await _store.Retrieve(template.Id);

            if (
                !sudo &&
                template.Iso.NotEmpty() &&
                template.Iso != entity.Iso &&
                !IsoPathRule.IsInFolder(template.Iso, entity.WorkspaceId)
            )
            {
                throw new ActionForbidden();
            }

            Mapper.Map<ChangedTemplate, Data.Template>(template, entity);

            await _store.Update(entity);

            return Mapper.Map<Template>(await _store.LoadWithParent(entity.Id));
        }

        /// <summary>
        /// associate cloned template to a new source
        /// </summary>
        /// <remarks>
        /// Supports source template revisions by allowing association with a new source
        /// </remarks>
        /// <param name="model"></param>
        /// <returns></returns>
        public async Task<Template> ReLink(TemplateReLink model)
        {
            var entity = await _store.LoadWithParent(model.TemplateId);
            var source = await _store.LoadWithParent(model.ParentId);

            if (entity.ParentId != source.ParentId)
                throw new TemplateNotPublished();

            entity.ParentId = source.Id;

            await _store.Update(entity);

            return Mapper.Map<Template>(entity);
        }

        public async Task<Template> Link(TemplateLink newlink, bool sudo)
        {
            if (!sudo && await _store.AtTemplateLimit(newlink.WorkspaceId))
                throw new TemplateLimitReached();

            var workspace = await _store.DbContext.Workspaces
                .FirstOrDefaultAsync(w => w.Id == newlink.WorkspaceId)
            ;

            var entity = await _store.Retrieve(newlink.TemplateId);

            string name = entity.Name.Length > 64
                ? entity.Name[..64]
                : entity.Name
            ;

            var newTemplate = new Data.Template
            {
                ParentId = entity.Id,
                IsLinked = true,
                WorkspaceId = workspace.Id,
                Name = $"{name}-{new Random().Next(100, 999)}",
                Description = entity.Description,
                Iso = entity.Iso,
                Networks = entity.Networks,
                Guestinfo = entity.Guestinfo
            };

            await _store.Create(newTemplate);

            return Mapper.Map<Template>(
                await _store.Load(newTemplate.Id)
            );
        }

        public async Task<Template> Unlink(TemplateLink link) //CLONE
        {
            var entity = await _store.LoadWithParent(link.TemplateId);

            if (entity.IsLinked)
            {
                TemplateUtility tu = new(entity.Parent.Detail)
                {
                    Name = entity.Name
                };

                tu.LocalizeDiskPaths(entity.Workspace.Id, entity.Id);

                entity.Detail = tu.ToString();

                entity.IsLinked = false;

                await _store.Update(entity);
            }

            return Mapper.Map<Template>(
                await _store.Load(link.TemplateId)
            );
        }

        public async Task<Template> Delete(string id)
        {
            var entity = await _store.Retrieve(id);

            if (await _store.HasDescendents(id))
                throw new TemplateHasDescendents();

            // delete associated vm
            var deployable = await GetDeployableTemplate(id);

            await _pod.DeleteAll($"{deployable.Name}#{deployable.IsolationTag}");

            // if root template, delete disk(s)
            if (entity.IsLinked.Equals(false))
            {
                string[] shared = ExcludeSharedDisks(deployable, await OtherTemplateDetails(id));

                if (shared.Length > 0)
                {
                    Logger.LogWarning(
                        "template {templateId} shares {sharedDisks} with another template; leaving them in place",
                        id,
                        string.Join(", ", shared)
                    );
                }

                await _pod.DeleteDisks(deployable);
            }

            await _store.Delete(id);

            return Mapper.Map<Template>(entity);
        }

        /// <summary>
        /// The detail of every template except one
        /// </summary>
        /// <remarks>
        /// Read whole rather than narrowed in the database by the disk path, because a path is stored
        /// inside a json document that escapes it: an apostrophe or a non-ascii character in a path
        /// is a \uXXXX sequence in the column, so a substring predicate would miss the very row that
        /// shares the disk. Deleting a template is rare, and a candidate row has to be parsed to be
        /// believed anyway.
        /// </remarks>
        private async Task<string[]> OtherTemplateDetails(string id)
        {
            return await _store.List()
                .Where(t => t.Id != id && t.Detail != null)
                .Select(t => t.Detail)
                .ToArrayAsync()
            ;
        }

        /// <summary>
        /// Drop the disks another template also uses, and name what was dropped
        /// </summary>
        /// <remarks>
        /// On vSphere, clones made before Clone localized disk paths still carry their source's disk
        /// paths, and DeleteDisks only checks that a path is in the workspace's folder, so deleting
        /// one of them would delete a disk the source still needs. Removing those disks from the
        /// deployable template keeps the hypervisor away from them and lets the rest of the delete
        /// proceed. A detail that cannot be parsed is read as claiming nothing, so one bad row cannot
        /// block every delete. Proxmox is covered by OwnsTemplateVm. From #129.
        /// </remarks>
        internal static string[] ExcludeSharedDisks(VmTemplate deployable, IEnumerable<string> otherDetails)
        {
            if (deployable.Disks is not { Length: > 0 })
                return [];

            string[] claimed = [.. otherDetails
                .Select(AsTemplateOrNull)
                .Where(t => t is not null)
                .SelectMany(t => t.Disks ?? [])
                .Select(d => d.Path)
                .Distinct()
            ];

            var shared = new List<string>();
            var keep = new List<VmDisk>();

            foreach (VmDisk disk in deployable.Disks)
            {
                if (claimed.Any(path => SameDiskFile(path, disk.Path)))
                    shared.Add(disk.Path);
                else
                    keep.Add(disk);
            }

            deployable.Disks = [.. keep];

            return [.. shared];
        }

        /// <summary>
        /// Whether two datastore paths name the same disk file
        /// </summary>
        /// <remarks>
        /// Compared by folder and file rather than as whole strings, so that the datastore prefix a
        /// path may or may not carry does not decide whether a disk is shared. Ambiguity resolves
        /// toward shared, because leaving a disk in place is recoverable and deleting one that is
        /// still in use is not.
        /// </remarks>
        internal static bool SameDiskFile(string a, string b)
        {
            if (a.IsEmpty() || b.IsEmpty())
                return false;

            var x = new DatastorePath(a);
            var y = new DatastorePath(b);

            return SameName(x.Folder, y.Folder) && SameName(x.File, y.File);
        }

        private static bool SameName(string a, string b)
            => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A template detail as a template, or null if it is not one
        /// </summary>
        private static VmTemplate AsTemplateOrNull(string detail)
        {
            // An empty detail would be filled in with a placeholder disk, which is not a claim on
            // anything, and the template it belongs to resolves its real disks through its parent.
            if (detail.IsEmpty())
                return null;

            try
            {
                return new TemplateUtility(detail).AsTemplate();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public async Task<VmTemplate> GetDeployableTemplate(string id, string tag = "")
        {
            var entity = await _store.Load(id);

            string isolationTag = entity.WorkspaceId
                ?? Guid.Empty.ToString()
            ;

            var converged = Mapper.Map<ConvergedTemplate>(entity);

            converged.Iso = CheckDeployIso(Logger, converged.Iso, entity.WorkspaceId, entity.Name, isolationTag);

            return converged
                .ToVirtualTemplate(isolationTag, _pod.GuestSettingSeparators)
                .SetHostAffinity(entity.Workspace?.HostAffinity ?? false)
            ;
        }

        /// <summary>
        /// The ISO path to mount at deploy. A stored path outside <paramref name="workspaceId"/>'s folder, the
        /// VM's own (<paramref name="isolationTag"/>) folder and the public folder still deploys, with a warning; a
        /// path with a <c>..</c> segment is not mounted.
        /// </summary>
        internal static string CheckDeployIso(ILogger logger, string iso, string workspaceId, string vmName, string isolationTag)
        {
            if (string.IsNullOrEmpty(iso))
                return iso;

            if (IsoPathRule.HasParentSegment(iso))
            {
                logger.LogWarning(
                    "vm {vmName}#{isolationTag} has ISO path {iso} with a parent segment; deploying it with no ISO",
                    vmName, isolationTag, iso);
                return "";
            }

            if (!IsoPathRule.IsInFolder(iso, workspaceId, isolationTag))
            {
                logger.LogWarning(
                    "vm {vmName}#{isolationTag} has ISO path {iso} outside its workspace's, its own and the public ISO folders",
                    vmName, isolationTag, iso);
            }

            return iso;
        }

        public async Task<Dictionary<string, string>> ResolveKeys(string[] keys)
        {
            var map = new Dictionary<string, string>();

            foreach (string key in keys.Distinct())
            {
                var val = await _store.ResolveKey(key);

                map.Add(key, $"{val ?? "__orphaned"}#{key}");
            }

            return map;
        }

        public async Task<string[]> DiskReport()
        {
            var list = await _store.List().ToArrayAsync();

            return [.. list
                .SelectMany(t =>
                    new TemplateUtility(t.Detail, "").AsTemplate().Disks
                )
                .Select(d => d.Path.Replace("[ds] ", ""))
                .Distinct()
                .OrderBy(x => x)]
            ;
        }

        /// <summary>
        /// Check health by hitting database and hypervisor
        /// </summary>
        /// <param name="id">Template Id</param>
        /// <returns></returns>
        public async Task<bool> CheckHealth(string id)
        {
            var template = await GetDeployableTemplate(id);
            var vm = await _pod.Refresh(template);
            return vm.Status == "initialized"; // healthy is 'initialized' for existing template
        }

        [GeneratedRegex(@"v(\d+)$")]
        private static partial Regex NameVersionRegex();
    }
}
