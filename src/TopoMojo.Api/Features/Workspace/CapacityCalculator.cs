// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Text.Json;
using TopoMojo.Api.Models;
using TopoMojo.Hypervisor;

namespace TopoMojo.Api.Services
{
    /// <summary>
    /// Works out what one gamespace of a workspace needs and how many fit in what the
    /// hypervisor has free. Advisory: nothing is reserved, so two callers can both be
    /// told the same capacity is free.
    /// </summary>
    public static class CapacityCalculator
    {
        /// <summary>
        /// Memory and vcpus for one gamespace, sized the way a deploy sizes it: ram in GB
        /// (0 deploys as 1 GB), cpu as "sockets x cores", replicas expanded and capped
        /// at the replica limit. A workspace with variants is sized by its largest one.
        /// </summary>
        /// <param name="variantCount">Variants the challenge defines. Deploy only picks
        /// variants 1 through this count (1 when there are none), so a template for a
        /// variant beyond it never deploys and is left out.</param>
        public static WorkspaceDemand Demand(
            IEnumerable<ConvergedTemplate> templates,
            int players,
            int replicaLimit,
            int variantCount = int.MaxValue)
        {
            int deployable = Math.Max(variantCount, 1);

            var list = templates
                .Where(t => t.Variant <= deployable)
                .ToArray();

            var variants = list
                .Where(t => t.Variant > 0)
                .Select(t => t.Variant)
                .Distinct()
                .DefaultIfEmpty(0);

            return variants
                .Select(v => Sum(
                    list.Where(t => t.Variant == 0 || t.Variant == v),
                    players,
                    replicaLimit))
                .OrderByDescending(d => d.MemoryMb)
                .ThenByDescending(d => d.Vcpu)
                .First();
        }

        /// <summary>
        /// Upper bound on a fit, so a tiny gamespace on a large cluster can't run the
        /// packing loop for long.
        /// </summary>
        internal const int MaxFits = 100_000;

        public static WorkspaceCapacity Fit(
            WorkspaceDemand demand,
            HypervisorCapacity capacity,
            int requested,
            int headroomPercent,
            bool hostAffinity)
        {
            headroomPercent = Math.Clamp(headroomPercent, 0, 90);

            string placement = hostAffinity ? capacity.AffinityPlacement : capacity.Placement;

            // nodes with no group, or a group the snapshot doesn't list, form one group with no pool limit
            var info = capacity.Groups
                .Where(g => g.Id is not null)
                .GroupBy(g => g.Id)
                .ToDictionary(g => g.Key, g => g.First());

            var groups = capacity.Nodes
                .GroupBy(n => n.Group ?? "")
                .Select(g => GroupFree.Of(g.ToArray(), info.GetValueOrDefault(g.Key), headroomPercent))
                .ToArray();

            long freeMb = groups.Sum(g => Math.Min(g.Nodes.Sum(), g.PoolMb ?? long.MaxValue));

            int? fits = null;
            string limitedBy = null;

            if (demand.MemoryMb > 0 && !demand.MemoryUnknown)
            {
                long[] vms = demand.VmMemoryMb.Length > 0 ? demand.VmMemoryMb : [demand.MemoryMb];

                long withPools = groups.Sum(g => FitGroup(g.Nodes, g.PoolMb, vms, placement));
                long hostsOnly = groups.Sum(g => FitGroup(g.Nodes, null, vms, placement));

                fits = (int)Math.Min(withPools, MaxFits);
                limitedBy = withPools < hostsOnly ? "pool" : "memory";
            }

            var available = capacity.Nodes.Where(n => n.Available).ToArray();
            int cores = available.Sum(n => n.CpuCores);

            return new WorkspaceCapacity
            {
                Provider = capacity.Provider,
                AsOf = capacity.AsOf,
                Requested = requested,
                Fits = fits,
                Sufficient = fits is null || fits >= requested,
                EstimateUnknown = demand.MemoryUnknown,
                LimitedBy = fits is null || fits >= requested ? null : limitedBy,
                HeadroomPercent = headroomPercent,
                Placement = placement,
                PerInstance = demand,
                MemoryFreeMb = freeMb,
                MemoryTotalMb = available.Sum(n => n.MemoryTotalMb),
                CpuCores = cores,
                CpuUsagePercent = cores > 0
                    ? Math.Round(available.Sum(n => n.CpuUsagePercent * n.CpuCores) / cores, 1)
                    : 0
            };
        }

        /// <summary>
        /// Drops the cluster-wide totals, leaving the fit. For callers who may plan launches
        /// but are not meant to see how big the hypervisor is.
        /// </summary>
        public static WorkspaceCapacity WithoutClusterTotals(WorkspaceCapacity capacity)
        {
            capacity.MemoryFreeMb = null;
            capacity.MemoryTotalMb = null;
            capacity.CpuCores = null;
            capacity.CpuUsagePercent = null;
            capacity.Nodes = [];

            return capacity;
        }

        private sealed record GroupFree(long[] Nodes, long? PoolMb)
        {
            public static GroupFree Of(HypervisorCapacityNode[] nodes, HypervisorCapacityGroup group, int headroomPercent)
            {
                var free = nodes.Select(n => NodeFreeMb(n, headroomPercent)).ToArray();
                long? limit = group?.PoolMemoryFreeMb;

                // the cluster hands out less than the hosts' raw memory, so the pool limit
                // can't be looser than what effective memory leaves after current use
                if (group?.EffectiveMemoryMb is long effective)
                {
                    long usedMb = nodes.Where(n => n.Available).Sum(n => n.MemoryUsedMb);
                    long left = Math.Max(0, effective * (100 - headroomPercent) / 100 - usedMb);
                    limit = limit.HasValue ? Math.Min(limit.Value, left) : left;
                }

                return new GroupFree(free, limit);
            }
        }

        /// <summary>
        /// How many gamespaces one group takes. With node placement each gamespace has to fit
        /// whole on one node. With spread placement each vm goes to a node on its own; the vms
        /// are packed largest first onto the node with the most free memory, which is close to
        /// how DRS and the Proxmox node pick behave.
        /// </summary>
        internal static long FitGroup(long[] nodeFreeMb, long? poolFreeMb, long[] vmMemoryMb, string placement)
        {
            long total = vmMemoryMb.Sum();

            if (total <= 0 || nodeFreeMb.Length == 0)
                return 0;

            long poolFits = poolFreeMb.HasValue ? poolFreeMb.Value / total : MaxFits;

            if (placement == CapacityPlacement.Node)
                return Math.Min(Math.Min(nodeFreeMb.Sum(f => f / total), poolFits), MaxFits);

            long bound = Math.Min(Math.Min(nodeFreeMb.Sum() / total, poolFits), MaxFits);

            var sizes = vmMemoryMb.OrderByDescending(x => x).ToArray();
            var left = (long[])nodeFreeMb.Clone();
            var trial = new long[left.Length];
            long count = 0;

            while (count < bound)
            {
                Array.Copy(left, trial, left.Length);

                foreach (long size in sizes)
                {
                    int best = 0;
                    for (int i = 1; i < trial.Length; i++)
                        if (trial[i] > trial[best])
                            best = i;

                    if (trial[best] < size)
                        return count;

                    trial[best] -= size;
                }

                (left, trial) = (trial, left);
                count++;
            }

            return count;
        }

        private static long NodeFreeMb(HypervisorCapacityNode node, int headroomPercent)
        {
            if (!node.Available)
                return 0;

            long usable = node.MemoryTotalMb * (100 - headroomPercent) / 100;

            return Math.Max(0, usable - node.MemoryUsedMb);
        }

        private static WorkspaceDemand Sum(IEnumerable<ConvergedTemplate> templates, int players, int replicaLimit)
        {
            var demand = new WorkspaceDemand();
            var vms = new List<long>();

            foreach (var template in templates)
            {
                VmTemplate vm;

                try
                {
                    vm = new TemplateUtility(template.Detail).AsTemplate();
                }
                catch (JsonException)
                {
                    // Deploy substitutes a challenge's ##macros## into Detail before it parses
                    // it; here they are still raw, so a macro in a number such as "ram" can't
                    // be read. The size of this vm is not known until a gamespace is deployed.
                    demand.MemoryUnknown = true;
                    continue;
                }

                // matches the replica expansion in GamespaceService.Deploy
                int replicas = template.Replicas < 0
                    ? Math.Max(players, 1)
                    : Math.Min(template.Replicas, replicaLimit);

                replicas = Math.Max(replicas, 1);

                long memoryMb = (long)(vm.Ram > 0 ? vm.Ram : 1) * 1024;

                demand.VmCount += replicas;
                demand.MemoryMb += replicas * memoryMb;
                demand.Vcpu += replicas * Vcpu(vm.Cpu);
                vms.AddRange(Enumerable.Repeat(memoryMb, replicas));
            }

            demand.VmMemoryMb = [.. vms];

            return demand;
        }

        // Same parse as the hypervisors: "sockets x cores", each part defaulting to 1.
        internal static int Vcpu(string cpu)
        {
            string[] p = (cpu ?? "").Split('x');

            if (!int.TryParse(p[0], out int sockets) || sockets < 1)
                sockets = 1;

            if (p.Length <= 1 || !int.TryParse(p[1], out int cores) || cores < 1)
                cores = 1;

            return sockets * cores;
        }
    }
}
