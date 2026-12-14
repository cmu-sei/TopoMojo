// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System;

namespace TopoMojo.Hypervisor
{
    /// <summary>
    /// Point-in-time memory, cpu and disk figures for the compute and storage a hypervisor
    /// deploys to. Memory is the figure that decides how many gamespaces fit; cpu and disk
    /// are reported for information, because vcpus are overcommitted as a matter of course
    /// and linked clones make a gamespace's disk use unpredictable.
    /// </summary>
    public class HypervisorCapacity
    {
        public string Provider { get; set; }
        public DateTimeOffset AsOf { get; set; }

        /// <summary>
        /// True when a client could not be read, so some hosts appear as unavailable
        /// placeholders and the figures understate what is there. Not cached.
        /// </summary>
        public bool Partial { get; set; }
        public HypervisorCapacityNode[] Nodes { get; set; } = [];

        /// <summary>
        /// The places a gamespace is deployed into as a whole: a vSphere client (a cluster or
        /// a standalone host), or the Proxmox cluster. Every node belongs to one group.
        /// </summary>
        public HypervisorCapacityGroup[] Groups { get; set; } = [];

        /// <summary>
        /// How the vms of a gamespace without host affinity are placed. One of
        /// <see cref="CapacityPlacement"/>.
        /// </summary>
        public string Placement { get; set; } = CapacityPlacement.Spread;

        /// <summary>
        /// How the vms of a gamespace with host affinity are placed. One of
        /// <see cref="CapacityPlacement"/>.
        /// </summary>
        public string AffinityPlacement { get; set; } = CapacityPlacement.Node;

        /// <summary>
        /// The storage named by Pod:VmStore and Pod:DiskStore. Shared storage appears once;
        /// local storage appears once per node that has it. Empty on Proxmox, which deploys
        /// linked clones onto the storage of the template vms rather than a configured store.
        /// </summary>
        public HypervisorCapacityStorage[] Storage { get; set; } = [];

        /// <summary>
        /// Memory still available to TopoMojo under resource pool limits, summed across groups,
        /// when every group has a limit (vSphere). Null when any group is unlimited or the
        /// hypervisor has no pools.
        /// </summary>
        public long? PoolMemoryFreeMb { get; set; }
    }

    public static class CapacityPlacement
    {
        /// <summary>
        /// A gamespace goes to one group, and each of its vms goes to whichever node of that
        /// group the hypervisor picks.
        /// </summary>
        public const string Spread = "spread";

        /// <summary>
        /// Every vm of a gamespace goes to the same node.
        /// </summary>
        public const string Node = "node";
    }

    public class HypervisorCapacityGroup
    {
        public string Id { get; set; }
        public string Name { get; set; }

        /// <summary>
        /// Memory left under the resource pool limits that apply to this group. Null when no
        /// limit applies.
        /// </summary>
        public long? PoolMemoryFreeMb { get; set; }

        /// <summary>
        /// Memory the cluster can actually hand to vms, after the hypervisor's own overhead.
        /// Runs below the hosts' raw memory. Null when the hypervisor doesn't report it.
        /// </summary>
        public long? EffectiveMemoryMb { get; set; }
    }

    public class HypervisorCapacityNode
    {
        /// <summary>
        /// Unique across the snapshot. Names can repeat, such as two standalone ESXi hosts
        /// reached through different clients.
        /// </summary>
        public string Id { get; set; }
        public string Name { get; set; }

        /// <summary>
        /// Id of the <see cref="HypervisorCapacityGroup"/> the node belongs to.
        /// </summary>
        public string Group { get; set; }

        /// <summary>
        /// False for nodes that are offline, disconnected, or in maintenance. Their
        /// figures are reported but never counted as free.
        /// </summary>
        public bool Available { get; set; }
        public long MemoryTotalMb { get; set; }
        public long MemoryUsedMb { get; set; }
        public int CpuCores { get; set; }
        public double CpuUsagePercent { get; set; }
    }

    public class HypervisorCapacityStorage
    {
        /// <summary>
        /// Unique across the snapshot. Local stores on different nodes can share a name.
        /// </summary>
        public string Id { get; set; }
        public string Name { get; set; }

        /// <summary>
        /// The node that owns local storage. Null for shared storage.
        /// </summary>
        public string Node { get; set; }
        public bool Shared { get; set; }
        public bool Available { get; set; }
        public long TotalMb { get; set; }
        public long UsedMb { get; set; }
    }
}
