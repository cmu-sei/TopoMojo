// Copyright 2025 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TopoMojo.Hypervisor.Extensions;

namespace TopoMojo.Hypervisor.vSphere
{
    public partial class VSphereHypervisorService : IHypervisorService, IHostedService
    {
        public VSphereHypervisorService(
            HypervisorServiceConfiguration options,
            ILoggerFactory mill,
            IHttpClientFactory httpClientFactory
        )
        {
            _options = options;
            _mill = mill;
            _httpClientFactory = httpClientFactory;
            _logger = _mill.CreateLogger<VSphereHypervisorService>();
            _hostCache = new ConcurrentDictionary<string, VimClient>();
            _affinityMap = [];
            _vmCache = new ConcurrentDictionary<string, Vm>();
            _vlanman = new VlanManager(_options.Vlan);

            NormalizeOptions(_options);
            _ = Task.Run(DeploymentHandler);
        }

        private readonly HypervisorServiceConfiguration _options;
        private readonly VlanManager _vlanman;

        private readonly ILogger<VSphereHypervisorService> _logger;
        private readonly ILoggerFactory _mill;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ConcurrentDictionary<string, VimClient> _hostCache;
        private readonly Dictionary<string, VimClient> _affinityMap;
        private readonly ConcurrentDictionary<string, Vm> _vmCache;
        private readonly BlockingCollection<DeploymentContext> DeploymentCollection = [];
        public HypervisorServiceConfiguration Options { get { return _options; } }

        // vSphere carries Guest Settings in the virtual machine's ExtraConfig, where a ';' has no
        // meaning to any parser in the path, so its authoring syntax accepts ';' as a separator in
        // addition to newlines.
        public static readonly char[] GuestSettingSeparatorSet = [';', '\n', '\r'];
        public IReadOnlyList<char> GuestSettingSeparators => GuestSettingSeparatorSet;

        public async Task ReloadHost(string hostname)
        {
            string host = "https://" + hostname + "/sdk";
            await AddHost(host);
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            InitHost(_options.Url);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            foreach (var host in _hostCache.Values)
            {
                host.Disconnect().Wait(cancellationToken);
            }
            return Task.CompletedTask;
        }

        // TODO: refactor this as InitializationProgress
        public async Task<Vm> Refresh(VmTemplate template)
        {
            string target = template.Name + "#" + template.IsolationTag;

            Vm vm = await Load(target);

            if (vm == null)
            {
                vm = new Vm() { Name = target, Status = "created" };

                int[] progress = await VerifyDisks(template);

                if (progress.Length == 0 || progress.Sum() == 100 * progress.Length)
                {
                    vm.Status = "initialized";
                }
                else if (progress.Sum() >= 0)
                {
                    vm.Task = new VmTask
                    {
                        Name = "initializing",
                        Progress = progress.Sum() / progress.Length
                    };
                }
            }

            return vm;
        }

        public async Task<Vm> Deploy(VmTemplate template, bool privileged = false)
        {

            var vm = await Load(template.Name + "#" + template.IsolationTag);
            if (vm != null)
                return vm;

            VimClient host = FindHostByAffinity(template.IsolationTag);
            _logger.LogDebug("deploy: host {host}", host.Name);

            NormalizeTemplate(template, host.Options, privileged);
            _logger.LogDebug("deploy: normalized {template}", template.Name);

            // ensure disks exists
            if (template.Disks.Length != 0 && (await VerifyNormalizedDisks(template, host)).Any(i => i < 100))
                throw new Exception("Template disks have not been prepared.");

            if (!host.Options.IsNsxNetwork && !host.Options.Uplink.StartsWith("nsx."))
            {
                _logger.LogDebug("deploy: reserve vlans ");
                _vlanman.ReserveVlans(template, host.Options.IsVCenter);
            }

            _logger.LogDebug("deploy: {template} on {host}", template.Name, host.Name);
            return await host.Deploy(template);
        }

        public async Task SetAffinity(string isolationTag, Vm[] vms, bool start)
        {
            _logger.LogDebug("setaffinity: find host ");
            VimClient host = FindHostByAffinity(isolationTag);

            _logger.LogDebug("setaffinity: setting affinity ");
            await host.SetAffinity(isolationTag, vms, start);
        }

        public async Task<Vm> Load(string id)
        {
            await Task.Delay(0);

            Vm vm = _vmCache.Values.Where(o => o.Id == id || o.Name == id).FirstOrDefault();

            if (vm != null)
                CheckProgress(vm);

            return vm;
        }

        private void CheckProgress(Vm vm)
        {
            if (vm.Task != null && (vm.Task.Progress < 0 || vm.Task.Progress > 99))
            {
                vm.Task = null;
                _vmCache.TryUpdate(vm.Id, vm, vm);
            }
        }

        private Vm[] CheckProgress(Vm[] vms)
        {
            foreach (Vm vm in vms)
                CheckProgress(vm);

            return vms;
        }

        public async Task<Vm> ChangeState(VmOperation op)
        {
            Vm vm = null;
            switch (op.Type)
            {
                case VmOperationType.Start:
                    vm = await Start(op.Id);
                    break;

                case VmOperationType.Reset:
                    _ = await Stop(op.Id);
                    vm = await Start(op.Id);
                    break;

                case VmOperationType.Stop:
                    vm = await Stop(op.Id);
                    break;

                case VmOperationType.Save:
                    vm = await Save(op.Id);
                    break;

                case VmOperationType.Revert:
                    vm = await Revert(op.Id);
                    break;

                case VmOperationType.Delete:
                    vm = await Delete(op.Id);
                    break;
            }
            return vm;
        }

        public async Task<Vm> Start(string id)
        {
            _logger.LogDebug("starting {id}", id);
            var ctx = GetVmContext(id);
            return await ctx.Host.Start(ctx.Vm.Id);
        }

        public async Task<Vm> Stop(string id)
        {
            _logger.LogDebug("stopping {id}", id);
            var ctx = GetVmContext(id);
            return await ctx.Host.Stop(ctx.Vm.Id);
        }

        public async Task<Vm> Save(string id)
        {
            _logger.LogDebug("saving {id}", id);
            var ctx = GetVmContext(id);
            return await ctx.Host.Save(ctx.Vm.Id);
        }

        public async Task<Vm> Revert(string id)
        {
            _logger.LogDebug("reverting {id}", id);
            var ctx = GetVmContext(id);
            return await ctx.Host.Revert(ctx.Vm.Id);
        }

        public async Task<Vm> Delete(string id)
        {
            _logger.LogDebug("deleting {id}", id);
            var ctx = GetVmContext(id);
            Vm vm = await ctx.Host.Delete(ctx.Vm.Id);
            // RefreshAffinity(); //TODO: fix race condition here
            return vm;
        }

        public async Task StartAll(string target)
        {
            _logger.LogDebug("starting all matching {target}", target);
            await Task.WhenAll(
                (await Find(target)).Select(vm => Start(vm.Id))
            );
        }
        public async Task StopAll(string target)
        {
            _logger.LogDebug("stopping all matching {target}", target);
            await Task.WhenAll(
                (await Find(target)).Select(vm => Stop(vm.Id))
            );
        }

        public async Task DeleteAll(string target)
        {
            _logger.LogDebug("deleting all matching {target}", target);
            await Task.WhenAll(
                (await Find(target)).Select(vm => Delete(vm.Id))
            );
            RefreshAffinity();
        }

        public async Task<Vm> ChangeConfiguration(string id, VmKeyValue change, bool sudo = false)
        {
            _logger.LogDebug("changing {id} {key} = {value}", id, change.Key, change.Value);

            var ctx = GetVmContext(id);

            var segments = change.Value.Split(':');
            string val = segments.First();
            string tag = segments.Length > 1
                ? $":{segments.Last()}"
                : "";

            //sanitize inputs
            if (change.Key == "iso")
            {
                var isopath = new DatastorePath(val);
                isopath.Merge(ctx.Host.Options.IsoStore);
                change = new VmKeyValue
                {
                    Key = "iso",
                    Value = isopath.ToString() + tag
                };
            }

            if (change.Key == "net" && !sudo && !change.Value.StartsWith("_none_"))
            {
                var vmo = await GetVmNetOptions(ctx.Vm.Name.Tag());
                if (!vmo.Net.Contains(val))
                    throw new InvalidOperationException();
            }

            return await ctx.Host.Change(ctx.Vm.Id, change);
        }

        public async Task<HypervisorCapacity> GetCapacity()
        {
            var reads = _hostCache.Values
                .Select(async host =>
                {
                    try
                    {
                        return await host.GetCapacity();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Capacity read failed for {host}", host.Name);
                        return Unreachable(host.Name);
                    }
                })
                .ToArray();

            var results = await Task.WhenAll(reads);

            if (results.Length == 0 || results.All(x => x.Partial))
                throw new InvalidOperationException("No vSphere host returned capacity.");

            return Combine(results);
        }

        /// <summary>
        /// Stands in for a client that could not be read: one host that is listed but not
        /// available, so it shows in the admin view and holds no free memory.
        /// </summary>
        internal static HypervisorCapacity Unreachable(string host) => new()
        {
            Provider = "vsphere",
            AsOf = DateTimeOffset.UtcNow,
            Partial = true,
            Nodes = [new HypervisorCapacityNode { Id = host, Name = host, Group = host, Available = false }],
            Groups = [new HypervisorCapacityGroup { Id = host, Name = host }]
        };

        /// <summary>
        /// Merges the snapshots of every client. Each cluster or standalone host is its own
        /// placement group, because Deploy sends a whole gamespace to one client.
        /// </summary>
        internal static HypervisorCapacity Combine(HypervisorCapacity[] results)
        {
            var groups = results
                .SelectMany(x => x.Groups)
                .GroupBy(x => x.Id)
                .Select(g => g.First())
                .OrderBy(x => x.Id)
                .ToArray();

            return new HypervisorCapacity
            {
                Provider = "vsphere",
                AsOf = results.Min(x => x.AsOf),
                Partial = results.Any(x => x.Partial),
                // a host range can reach the same cluster through more than one client, so
                // hosts, clusters and datastores are counted once by id, never by name
                Nodes = results
                    .SelectMany(x => x.Nodes)
                    .GroupBy(x => x.Id)
                    .Select(g => g.First())
                    .OrderBy(x => x.Name)
                    .ThenBy(x => x.Id)
                    .ToArray(),
                Groups = groups,
                Placement = CapacityPlacement.Spread,
                AffinityPlacement = CapacityPlacement.Node,
                Storage = results
                    .SelectMany(x => x.Storage)
                    .GroupBy(x => x.Id)
                    .Select(g => g.First())
                    .OrderBy(x => x.Name)
                    .ThenBy(x => x.Node)
                    .ToArray(),
                PoolMemoryFreeMb = groups.Length > 0 && groups.All(x => x.PoolMemoryFreeMb.HasValue)
                    ? groups.Sum(x => x.PoolMemoryFreeMb.Value)
                    : null
            };
        }

        public async Task<Vm[]> Find(string term)
        {
            await Task.Delay(0);

            IEnumerable<Vm> q = _vmCache.Values;

            if (term.HasValue())
                q = q.Where(o => o.Id.Contains(term) || o.Name.Contains(term));

            return CheckProgress(q.ToArray());
        }

        public async Task<int[]> VerifyDisks(VmTemplate template)
        {
            VimClient host = FindHostByRandom();

            NormalizeTemplate(template, host.Options);

            return await VerifyNormalizedDisks(template, host);
        }

        private async Task<int[]> VerifyNormalizedDisks(VmTemplate template, VimClient host)
        {
            var result = new int[template.Disks.Length];

            int index = 0;
            foreach (var disk in template.Disks)
            {
                // check running tasks
                foreach (VimClient vhost in _hostCache.Values)
                {
                    result[index] = await vhost.TaskProgress(disk.Path);
                    if (result[index] >= 0)
                        break;
                }

                // check file existence
                if (result[index] < 0)
                    result[index] = (await host.FileExists(disk.Path)) ? 100 : -1;

                index += 1;
            }

            return result;
        }

        public async Task<int> CreateDisks(VmTemplate template)
        {
            VimClient host = FindHostByRandom();

            NormalizeTemplate(template, host.Options);

            int[] progress = await VerifyNormalizedDisks(template, host);

            if (progress.Length == 0)
                return 100;

            foreach (int index in MissingDiskIndexes(progress))
            {
                var disk = template.Disks[index];

                if (disk.Source.HasValue())
                {
                    await host.CloneDisk(disk.Source, disk.Path);
                    progress[index] = 0;
                }
                else
                {
                    await host.CreateDisk(disk);
                    progress[index] = 100;
                }
            }

            return 0;
        }

        // Positions of the disks that don't exist yet (progress -1), in template order.
        internal static int[] MissingDiskIndexes(int[] progress)
            => [.. Enumerable.Range(0, progress.Length).Where(i => progress[i] < 0)];

        public async Task DeleteDisks(VmTemplate template)
        {
            int[] progress = await VerifyDisks(template);

            VimClient host = FindHostByRandom();

            foreach (int index in DeletableDiskIndexes(template.Disks, progress, template.IsolationTag))
                await host.DeleteDisk(template.Disks[index].Path);
        }

        // Positions of the disks DeleteDisks may remove, in template order.
        internal static int[] DeletableDiskIndexes(VmDisk[] disks, int[] progress, string isolationTag)
            => [.. Enumerable.Range(0, disks.Length).Where(i =>
                // skip missing and pending
                progress[i] >= 100 &&
                // protect stock disks; only delete a disk if it is local to the workspace
                // i.e. the disk folder matches the workspaceId
                !string.IsNullOrEmpty(isolationTag) &&
                disks[i].Path.Contains(isolationTag))];

        public async Task<VmConsole> Display(string id)
        {
            var info = new VmConsole();

            try
            {
                var ctx = GetVmContext(id);

                info = new()
                {
                    Id = ctx.Vm.Id,
                    Name = ctx.Vm.Name.Untagged(),
                    IsolationId = ctx.Vm.Name.Tag(),
                    State = ctx.Vm.State,
                    Activity = VmActivity.FromTask(ctx.Vm.Task)
                };
                if (info.IsRunning && info.Activity?.Status != VmActivityStatus.Active)
                    info.Url = await ctx.Host.GetTicket(ctx.Vm.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not prepare console for vm {id}", id);
                info.Error = "The console is temporarily unavailable. Retrying.";
                if (info.State == null)
                    info.Activity = new VmActivity { Kind = VmActivityKind.Unknown };
            }

            return info;
        }

        public async Task<Vm> Answer(string id, VmAnswer answer)
        {
            var ctx = GetVmContext(id);
            return await ctx.Host.AnswerVmQuestion(ctx.Vm.Id, answer.QuestionId, answer.ChoiceKey);
        }

        public async Task<VmOptions> GetVmIsoOptions(string id)
        {
            VimClient host = FindHostByRandom();

            List<string> isos = [];

            string publicFolder = Guid.Empty.ToString();

            isos.AddRange(
                await host.GetFiles(host.Options.IsoStore + id + "/*.iso", false)
            );

            // Only add public folder if we're not already querying it
            if (id != publicFolder)
            {
                isos.AddRange(
                    await host.GetFiles(host.Options.IsoStore + publicFolder + "/*.iso", false)
                );
            }

            //translate actual path to display path
            isos = isos.Select(x => x.Replace(host.Options.IsoStore, "").Trim()).ToList();

            return new VmOptions
            {
                Iso = [.. isos]
            };
        }

        public async Task<VmOptions> GetAllIsoOptions()
        {
            VimClient host = FindHostByRandom();

            List<string> isos = [];

            isos.AddRange(
                await host.GetFiles(host.Options.IsoStore + "*.iso", true)
            );

            isos = isos
                .Select(x => x.Replace(host.Options.IsoStore, "").Trim())
                .Where(x => x.Contains('/'))
                .ToList();

            return new VmOptions
            {
                Iso = [.. isos]
            };
        }

        public async Task<TemplateSourceOptions> GetTemplateSourceOptions()
        {
            VimClient host = FindHostByRandom();

            var files = await host.GetFilesWithModified(host.Options.DiskStore + "*.vmdk", true);

            return new TemplateSourceOptions
            {
                Field = "disks",
                Sources = ToTemplateSources(files, host.Options)
            };
        }

        /// <summary>
        /// Maps datastore search results to the abstract paths templates use, dropping
        /// deployed vm disks and the extent/snapshot files behind each descriptor.
        /// The first folder names the owning workspace; a localized disk is named for its template.
        /// </summary>
        /// <remarks>
        /// Deployed vms are named "{template}#{isolation tag}", and so are their folders. Dropping any
        /// folder with a '#' covers a VmStore that is the DiskStore itself, or above it. A VmStore folder
        /// below the DiskStore is dropped too, with its {host} macro matching any host.
        /// </remarks>
        public static TemplateSource[] ToTemplateSources(IEnumerable<DatastoreFile> files, HypervisorServiceConfiguration options)
        {
            var diskStore = new DatastorePath(options.DiskStore + "x");
            var vmStore = new DatastorePath(options.VmStore + "x");
            string diskRoot = FolderRoot(diskStore);
            string vmRoot = FolderRoot(vmStore);

            Regex vmFolder = vmStore.Datastore == diskStore.Datastore
                && vmRoot.Length > diskRoot.Length && vmRoot.StartsWith(diskRoot)
                    ? new Regex("^" + Regex.Escape(vmRoot).Replace(Regex.Escape("{host}"), "[^/]*"), RegexOptions.IgnoreCase)
                    : null;

            return files
                .Select(f => (dp: new DatastorePath(f.Path), f.Modified))
                .Where(x => x.dp.Datastore == diskStore.Datastore)
                .Select(x => (rel: x.dp.Folder.HasValue() ? $"{x.dp.Folder.Trim('/')}/{x.dp.File}" : x.dp.File, x.Modified))
                .Where(x => x.rel.StartsWith(diskRoot))
                .Where(x => vmFolder is null || !vmFolder.IsMatch(x.rel))
                .Where(x => !x.rel[..(x.rel.LastIndexOf('/') + 1)].Contains('#'))
                .Where(x => !DiskExtentRegex().IsMatch(x.rel))
                .Select(x => (rel: x.rel[diskRoot.Length..], x.Modified))
                .DistinctBy(x => x.rel)
                .OrderBy(x => x.rel)
                .Select(x =>
                {
                    int slash = x.rel.IndexOf('/');
                    var localized = LocalizedDiskRegex().Match(x.rel);
                    return new TemplateSource
                    {
                        Name = $"[ds] {x.rel}",
                        WorkspaceId = slash > 0 ? x.rel[..slash] : null,
                        TemplateId = localized.Success ? localized.Groups[1].Value : null,
                        Modified = x.Modified
                    };
                })
                .ToArray();
        }

        // "[ds] /disks/x" and "[ds] disks/x" both root at "disks/"; a datastore root is ""
        private static string FolderRoot(DatastorePath path)
        {
            string folder = path.Folder?.Trim('/');
            return folder.HasValue() ? folder + "/" : "";
        }

        public async Task<VmOptions> GetVmNetOptions(string id)
        {
            await Task.Delay(0);
            return new VmOptions
            {
                Net = _vlanman.FindNetworks(id)
            };
        }
        public string Version
        {
            get
            {
                return "TopoMojo Pod Manager for vSphere, v1.0.0";
            }
        }

        private void NormalizeTemplate(VmTemplate template, HypervisorServiceConfiguration option, bool privileged = false)
        {
            if (!template.Iso.HasValue())
            {
                // need to have a backing file to add the cdrom device
                template.Iso = option.IsoStore + "null.iso";
            }

            var isopath = new DatastorePath(template.Iso);
            isopath.Merge(option.IsoStore);
            template.Iso = isopath.ToString();

            foreach (VmDisk disk in template.Disks)
            {
                if (!disk.Path.StartsWith(option.DiskStore)
                )
                {
                    DatastorePath dspath = new(disk.Path);
                    dspath.Merge(option.DiskStore);
                    disk.Path = dspath.ToString();
                }

                if (disk.Source.HasValue() && !disk.Source.StartsWith(option.DiskStore)
                )
                {
                    DatastorePath dspath = new(disk.Source);
                    dspath.Merge(option.DiskStore);
                    disk.Source = dspath.ToString();
                }
            }

            if (template.IsolationTag.HasValue())
            {
                template.Name = $"{template.Name.Untagged()}#{template.IsolationTag}";

                foreach (VmNet eth in template.Eth)
                {
                    if (!(privileged && _vlanman.Contains(eth.Net)))
                        eth.Net = $"{eth.Net.Untagged()}#{template.IsolationTag}";
                }
            }
        }

        private VmContext GetVmContext(string id)
        {
            var vm = _vmCache.Values.FirstOrDefault(v =>
                v.Id == id || v.Name == id
            ) ?? throw new InvalidOperationException("ResourceNotFound");

            return new VmContext
            {
                Vm = vm,
                Host = _hostCache[vm.Host]
            };
        }

        private void RefreshAffinity()
        {
            lock (_affinityMap)
            {
                List<string> tags = [];
                foreach (Vm vm in _vmCache.Values)
                {
                    string tag = vm.Name.Tag();
                    tags.Add(tag);
                    if (!_affinityMap.ContainsKey(tag))
                        _affinityMap.Add(tag, _hostCache[vm.Host]);
                }
                string[] stale = [.. _affinityMap.Keys.ToArray().Except(tags.Distinct())];
                foreach (string key in stale)
                    _affinityMap.Remove(key);
            }
        }

        private VimClient FindHostByAffinity(string tag)
        {
            VimClient host = null;
            lock (_affinityMap)
            {
                if (_affinityMap.TryGetValue(tag, out VimClient value))
                    host = value;
                else
                {
                    Vm vm = _vmCache.Values.Where(o => o.Name.EndsWith(tag)).FirstOrDefault();
                    if (vm != null)
                        host = _hostCache[vm.Host];
                    else
                        host = FindHostByFewestVms();
                    _affinityMap.Add(tag, host);
                }
            }
            return host;
        }

        private VimClient FindHostByFewestVms()
        {
            Dictionary<string, HostVmCount> hostCounts = [];
            foreach (VimClient host in _hostCache.Values)
            {
                if (!hostCounts.ContainsKey(host.Name))
                    hostCounts.Add(host.Name, new HostVmCount { Name = host.Name });
            }
            foreach (Vm vm in _vmCache.Values)
            {
                if (!hostCounts.ContainsKey(vm.Host))
                    hostCounts.Add(vm.Host, new HostVmCount { Name = vm.Host });
                hostCounts[vm.Host].Count += 1;
            }

            string hostname = hostCounts.Values
                .OrderBy(h => h.Count)
                .Select(h => h.Name)
                .FirstOrDefault();

            // string hostname = _vmCache.Values
            //     .GroupBy(o=>o.Host)
            //     .Select(g=> new { Host = g.Key, Count = g.Count()})
            //     .OrderBy(o=>o.Count).Select(o=>o.Host)
            //     .FirstOrDefault();

            if (hostname.HasValue() && _hostCache.TryGetValue(hostname, out VimClient value))
                return value;
            else
                return FindHostByRandom();
        }

        private VimClient FindHostByRandom()
        {
            int i = new Random().Next(0, _hostCache.Values.Count - 1);
            return _hostCache.Values.ElementAt(i);
        }

        private void InitHost(string host)
        {
            List<string> hosts = [];
            string match = HostRangeRegex().Match(host).Value;
            if (match.HasValue())
            {
                foreach (int i in match.ExpandRange())
                    hosts.Add(host.Replace(match, i.ToString()));
            }
            else
            {
                hosts.Add(host);
            }

            Parallel.ForEach(
                hosts,
                async (url) =>
                {
                    try
                    {
                        await AddHost(url);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to construct {url}", url);
                    }
                }
            );
        }

        private async Task AddHost(string url)
        {
            string hostname = new Uri(url).Host;
            _logger.LogDebug("Adding host {hostname}", hostname);

            if (_hostCache.TryGetValue(hostname, out VimClient value))
            {
                await value.Disconnect();
                _hostCache.TryRemove(hostname, out VimClient discard);
                await Task.Delay(100);
            }

            HypervisorServiceConfiguration hostOptions = _options.Clone();
            if (!url.EndsWith("/sdk")) url += "/sdk";

            hostOptions.Url = url;
            hostOptions.Host = hostname;
            var vHost = new VimClient(
                hostOptions,
                _vmCache,
                _vlanman,
                _mill.CreateLogger<VimClient>(),
                _httpClientFactory
            );
            _hostCache.AddOrUpdate(hostname, vHost, (k, v) => v = vHost);
            _logger.LogDebug("Added host {hostname}; cache: {count}", hostname, _hostCache.Values.Count);

        }

        protected class HostVmCount
        {
            public string Name { get; set; }
            public int Count { get; set; }
        }

        private static void NormalizeOptions(HypervisorServiceConfiguration options)
        {
            var regex = DatastoreEndsWithRegex();

            if (!regex.IsMatch(options.VmStore))
                options.VmStore += "/";

            if (!regex.IsMatch(options.DiskStore))
                options.DiskStore += "/";

            if (!regex.IsMatch(options.IsoStore))
                options.IsoStore += "/";
        }

        private Task DeploymentHandler()
        {
            foreach (var ctx in DeploymentCollection.GetConsumingEnumerable())
                _ = DeployBatch(ctx);

            return Task.CompletedTask;
        }

        private async Task DeployBatch(DeploymentContext ctx)
        {
            DateTimeOffset st = DateTimeOffset.UtcNow;

            _logger.LogDebug("DeployBatch: start {id}", ctx.Id);

            var existing = (await Find(ctx.Id)).Select(vm => vm.Name);
            var missing = ctx.Templates
                .Where(t => existing.Contains(t.Name).Equals(false))
                .ToArray()
            ;
            if (missing.Length == 0)
                return;

            if (_hostCache.Count == 1 && _hostCache.First().Value.Options.IsNsxNetwork)
            {
                if (existing.Any())
                {
                    await DeleteAll(ctx.Id);
                    missing = [.. ctx.Templates];
                }

                var eths = ctx.Templates.SelectMany(t => t.Eth).ToArray();

                string rand = new Random().Next(0xffff).ToString("x4");
                foreach (var eth in eths)
                {
                    if (!(ctx.Privileged && _vlanman.Contains(eth.Net)))
                        eth.Net += $"{rand}#{ctx.Id}";
                }

                await _hostCache.First().Value.PreDeployNets(eths, false);
            }

            var tasks = missing.Select(t => Deploy(t, ctx.Privileged)).ToArray();
            await Task.WhenAll(tasks);

            _logger.LogDebug("DeployBatch: complete {id} {duration}", ctx.Id, DateTimeOffset.UtcNow.Subtract(st).TotalSeconds);

            if (ctx.Affinity)
            {
                var vms = tasks.Select(t => t.Result).ToArray();

                await SetAffinity(ctx.Id, vms, true);

                foreach (var vm in vms)
                    vm.State = VmPowerState.Running;
            }

        }

        public async Task Deploy(DeploymentContext ctx, bool wait = false)
        {
            if (wait)
                await DeployBatch(ctx);
            else
                DeploymentCollection.Add(ctx);
        }

        public string GetIsoStorePath(string scopeId, string fileName)
            => $"{SanitizeDatastoreSegment(scopeId)}/{SanitizeIsoFilename(fileName)}";

        public IReadOnlyList<string> GetIsoStorePathCandidates(string scopeId, string fileName)
            => [GetIsoStorePath(scopeId, fileName)];

        public string GetIsoDatastorePath(string scopeId, string fileName)
            => $"{_options.IsoStore.TrimEnd('/')}/{GetIsoStorePath(scopeId, fileName)}";

        public async Task<string> UploadFileToDatastore(
            string datastorePath,
            string localFilePath)
        {
            var client = _hostCache.Values.FirstOrDefault()
                ?? throw new InvalidOperationException("Cannot upload to datastore: no vSphere connections available.");

            return await client.UploadFileToDatastore(datastorePath, localFilePath);
        }

        public async Task DeleteFileFromDatastore(string datastorePath)
        {
            var client = _hostCache.Values.FirstOrDefault()
                ?? throw new InvalidOperationException("Cannot delete from datastore: no vSphere connections available.");

            await client.DeleteFileFromDatastore(datastorePath);
        }

        private static string SanitizeDatastoreSegment(string value)
        {
            var invalid = Path.GetInvalidPathChars();
            return string.Concat(value.Where(c => !invalid.Contains(c))).Replace(" ", "_");
        }

        private static string SanitizeIsoFilename(string value)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return string.Concat(value.Replace(" ", "").Where(c => !invalid.Contains(c)));
        }

        [GeneratedRegex(@"\[[\d-,]*\]")]
        private static partial Regex HostRangeRegex();
        [GeneratedRegex("(]|/)$")]
        private static partial Regex DatastoreEndsWithRegex();
        // snapshot deltas are numbered from -000001, so a disk named for a date (win10-240115) isn't one
        [GeneratedRegex(@"-(flat|delta|sesparse|ctk|rdm|rdmp|digest|0\d{5})\.vmdk$", RegexOptions.IgnoreCase)]
        private static partial Regex DiskExtentRegex();
        // LocalizeDiskPaths names a template's disks {workspace}/{template}_{n}.vmdk; older ids have dashes
        [GeneratedRegex(@"/([0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})_\d+\.vmdk$", RegexOptions.IgnoreCase)]
        private static partial Regex LocalizedDiskRegex();
    }

}
