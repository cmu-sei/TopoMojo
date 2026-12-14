// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using TopoMojo.Api.Models;
using TopoMojo.Api.Services;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests;

public class CapacityCalculatorTests
{
    private static ConvergedTemplate Vm(int ram, string cpu, int replicas = 0, int variant = 0) => new()
    {
        Detail = $"{{\"ram\":{ram},\"cpu\":\"{cpu}\"}}",
        Replicas = replicas,
        Variant = variant
    };

    private static HypervisorCapacityNode Node(string name, long totalMb, long usedMb, bool available = true, string group = "g") => new()
    {
        Name = name, Group = group, Available = available, MemoryTotalMb = totalMb, MemoryUsedMb = usedMb, CpuCores = 8, CpuUsagePercent = 50
    };

    private static HypervisorCapacity Capacity(long? poolFreeMb, params HypervisorCapacityNode[] nodes) => new()
    {
        Provider = "test",
        AsOf = DateTimeOffset.UnixEpoch,
        Nodes = nodes,
        Groups = [new HypervisorCapacityGroup { Id = "g", PoolMemoryFreeMb = poolFreeMb }],
        Placement = CapacityPlacement.Spread,
        AffinityPlacement = CapacityPlacement.Node
    };

    private static WorkspaceDemand Demand(params long[] vmMemoryMb) => new()
    {
        VmCount = vmMemoryMb.Length, MemoryMb = vmMemoryMb.Sum(), Vcpu = vmMemoryMb.Length, VmMemoryMb = vmMemoryMb
    };

    [Fact]
    public void Demand_SumsRamInMbAndSocketsTimesCores()
    {
        var demand = CapacityCalculator.Demand([Vm(4, "1x2"), Vm(2, "2x2")], players: 1, replicaLimit: 5);

        Assert.Equal(2, demand.VmCount);
        Assert.Equal(6 * 1024, demand.MemoryMb);
        Assert.Equal(6, demand.Vcpu);
    }

    [Fact]
    public void Demand_ZeroRamDeploysAsOneGb()
    {
        var demand = CapacityCalculator.Demand([Vm(0, "1")], players: 1, replicaLimit: 5);

        Assert.Equal(1024, demand.MemoryMb);
    }

    [Theory]
    [InlineData(3, 1, 5, 3)]   // fixed replicas
    [InlineData(9, 1, 5, 5)]   // capped at the replica limit
    [InlineData(-1, 4, 5, 4)]  // follows the player count
    [InlineData(-1, 9, 5, 9)]  // player count is not capped
    [InlineData(0, 1, 5, 1)]   // always at least one vm
    public void Demand_ExpandsReplicasLikeDeploy(int replicas, int players, int limit, int expectedVms)
    {
        var demand = CapacityCalculator.Demand([Vm(1, "1", replicas)], players, limit);

        Assert.Equal(expectedVms, demand.VmCount);
        Assert.Equal(expectedVms * 1024, demand.MemoryMb);
    }

    [Fact]
    public void Demand_SizesByTheLargestVariantPlusCommonTemplates()
    {
        var demand = CapacityCalculator.Demand(
            [Vm(2, "1", variant: 0), Vm(4, "1", variant: 1), Vm(8, "1", variant: 2)],
            players: 1, replicaLimit: 5);

        Assert.Equal(2, demand.VmCount);
        Assert.Equal(10 * 1024, demand.MemoryMb);
    }

    [Fact]
    public void Demand_ARamMacroMakesTheEstimateUnknownInsteadOfThrowing()
    {
        var macro = new ConvergedTemplate { Detail = "{\"ram\":##ram##,\"cpu\":\"1\"}" };

        var demand = CapacityCalculator.Demand([Vm(2, "1"), macro], players: 1, replicaLimit: 5);
        var fit = CapacityCalculator.Fit(demand, Capacity(null, Node("a", 10240, 0)), 3, 0, false);

        Assert.True(demand.MemoryUnknown);
        Assert.True(fit.EstimateUnknown);
        Assert.Null(fit.Fits);
        Assert.True(fit.Sufficient);
    }

    [Fact]
    public void Demand_LeavesOutVariantsTheChallengeDoesNotDefine()
    {
        // two variants defined: an orphan variant 3 template never deploys
        var demand = CapacityCalculator.Demand(
            [Vm(2, "1", variant: 1), Vm(4, "1", variant: 2), Vm(64, "1", variant: 3)],
            players: 1, replicaLimit: 5, variantCount: 2);

        Assert.Equal(4 * 1024, demand.MemoryMb);
    }

    [Fact]
    public void Demand_NoChallengeVariantsStillDeploysVariantOne()
    {
        var demand = CapacityCalculator.Demand(
            [Vm(2, "1", variant: 1), Vm(8, "1", variant: 2)],
            players: 1, replicaLimit: 5, variantCount: 0);

        Assert.Equal(2 * 1024, demand.MemoryMb);
    }

    [Fact]
    public void Fit_LimitedByIsOnlySetWhenFewerFitThanRequested()
    {
        var capacity = Capacity(null, Node("a", 10240, 0));

        Assert.Null(CapacityCalculator.Fit(Demand(1024), capacity, 1, 0, false).LimitedBy);
        Assert.Equal("memory", CapacityCalculator.Fit(Demand(1024), capacity, 11, 0, false).LimitedBy);
    }

    [Theory]
    [InlineData("2x4", 8)]
    [InlineData("4", 4)]
    [InlineData("", 1)]
    [InlineData(null, 1)]
    [InlineData("junk", 1)]
    public void Vcpu_ParsesSocketsByCores(string cpu, int expected)
    {
        Assert.Equal(expected, CapacityCalculator.Vcpu(cpu));
    }

    [Fact]
    public void Fit_HoldsBackHeadroomOnEachHost()
    {
        // 10240 total, 20% headroom = 8192 usable, 2048 used = 6144 free = 3 x 2048
        var fit = CapacityCalculator.Fit(Demand(2048), Capacity(null, Node("a", 10240, 2048)), 3, 20, false);

        Assert.Equal(6144, fit.MemoryFreeMb);
        Assert.Equal(3, fit.Fits);
        Assert.True(fit.Sufficient);
        Assert.Null(fit.LimitedBy);
    }

    [Fact]
    public void Fit_InsufficientWhenFewerFitThanRequested()
    {
        var fit = CapacityCalculator.Fit(Demand(2048), Capacity(null, Node("a", 10240, 2048)), 4, 20, false);

        Assert.Equal(3, fit.Fits);
        Assert.False(fit.Sufficient);
    }

    [Fact]
    public void Fit_UsedPastHeadroomCountsAsZeroNotNegative()
    {
        var fit = CapacityCalculator.Fit(Demand(1024),
            Capacity(null, Node("a", 10240, 10000), Node("b", 10240, 0)), 1, 20, false);

        Assert.Equal(8192, fit.MemoryFreeMb);
        Assert.Equal(8, fit.Fits);
    }

    [Fact]
    public void Fit_IgnoresUnavailableHosts()
    {
        var fit = CapacityCalculator.Fit(Demand(1024),
            Capacity(null, Node("a", 10240, 0), Node("b", 10240, 0, available: false)), 1, 0, false);

        Assert.Equal(10, fit.Fits);
        Assert.Equal(10240, fit.MemoryTotalMb);
        Assert.Equal(8, fit.CpuCores);
    }

    [Fact]
    public void Fit_PoolLimitWinsWhenTighter()
    {
        var fit = CapacityCalculator.Fit(Demand(1024), Capacity(3072, Node("a", 10240, 0)), 4, 0, false);

        Assert.Equal(3072, fit.MemoryFreeMb);
        Assert.Equal(3, fit.Fits);
        Assert.Equal("pool", fit.LimitedBy);
    }

    [Fact]
    public void Fit_NodePlacementNeedsTheWholeGamespaceOnOneHost()
    {
        // two hosts with 3 GB free each: two 2 GB vms spread one per host, but neither host takes both
        var capacity = Capacity(null, Node("a", 3072, 0), Node("b", 3072, 0));

        var spread = CapacityCalculator.Fit(Demand(2048, 2048), capacity, 1, 0, hostAffinity: false);
        var node = CapacityCalculator.Fit(Demand(2048, 2048), capacity, 1, 0, hostAffinity: true);

        Assert.Equal(1, spread.Fits);
        Assert.Equal(CapacityPlacement.Spread, spread.Placement);
        Assert.Equal(0, node.Fits);
        Assert.Equal(CapacityPlacement.Node, node.Placement);
    }

    [Fact]
    public void Fit_SpreadPlacementStillNeedsEachVmToFitOnANode()
    {
        // 6 GB free in total, but a 4 GB vm fits on neither host
        var fit = CapacityCalculator.Fit(Demand(4096), Capacity(null, Node("a", 3072, 0), Node("b", 3072, 0)), 1, 0, false);

        Assert.Equal(0, fit.Fits);
    }

    [Fact]
    public void Fit_ProviderDecidesWhatAffinityMeans()
    {
        // Proxmox without HA ignores host affinity, so it reports spread for both
        var capacity = Capacity(null, Node("a", 3072, 0), Node("b", 3072, 0));
        capacity.AffinityPlacement = CapacityPlacement.Spread;

        Assert.Equal(1, CapacityCalculator.Fit(Demand(2048, 2048), capacity, 1, 0, hostAffinity: true).Fits);
    }

    [Fact]
    public void Fit_AGamespaceGoesWholeToOneGroup()
    {
        // vSphere host range: two clients with 10 GB free each, 12 GB gamespace fits in neither
        var capacity = Capacity(null, Node("a", 10240, 0, group: "x"), Node("b", 10240, 0, group: "y"));
        capacity.Groups = [new HypervisorCapacityGroup { Id = "x" }, new HypervisorCapacityGroup { Id = "y" }];

        Assert.Equal(0, CapacityCalculator.Fit(Demand(6144, 6144), capacity, 1, 0, false).Fits);
        Assert.Equal(2, CapacityCalculator.Fit(Demand(4096, 4096), capacity, 1, 0, false).Fits);
    }

    [Fact]
    public void Fit_PoolLimitIsAppliedPerGroup()
    {
        // group x is capped at 2 GB, group y is unlimited with 8 GB free
        var capacity = Capacity(null, Node("a", 8192, 0, group: "x"), Node("b", 8192, 0, group: "y"));
        capacity.Groups =
        [
            new HypervisorCapacityGroup { Id = "x", PoolMemoryFreeMb = 2048 },
            new HypervisorCapacityGroup { Id = "y" }
        ];

        var fit = CapacityCalculator.Fit(Demand(1024), capacity, 11, 0, false);

        Assert.Equal(10, fit.Fits);
        Assert.Equal(10240, fit.MemoryFreeMb);
        Assert.Equal("pool", fit.LimitedBy);
    }

    [Fact]
    public void Fit_EffectiveMemoryCapsWhatTheHostsReport()
    {
        // hosts report 10 GB free, but the cluster only hands out 8 GB in total and 2 GB is used
        var capacity = Capacity(null, Node("a", 10240, 2048));
        capacity.Groups[0].EffectiveMemoryMb = 8192;

        var fit = CapacityCalculator.Fit(Demand(1024), capacity, 7, 0, false);

        Assert.Equal(6, fit.Fits);
        Assert.Equal("pool", fit.LimitedBy);
    }

    [Fact]
    public void WithoutClusterTotals_KeepsTheFitAndDropsTheSizeOfTheHypervisor()
    {
        var fit = CapacityCalculator.Fit(Demand(1024), Capacity(null, Node("a", 10240, 0)), 11, 0, false);
        fit.Nodes = [Node("a", 10240, 0)];

        CapacityCalculator.WithoutClusterTotals(fit);

        Assert.Equal(10, fit.Fits);
        Assert.False(fit.Sufficient);
        Assert.Equal("memory", fit.LimitedBy);
        Assert.Null(fit.MemoryFreeMb);
        Assert.Null(fit.MemoryTotalMb);
        Assert.Null(fit.CpuCores);
        Assert.Null(fit.CpuUsagePercent);
        Assert.Empty(fit.Nodes);
    }

    [Fact]
    public void FitGroup_PacksLargestVmsFirst()
    {
        // two 8 GB hosts take two 4 + 2 + 2 GB gamespaces with nothing left over
        Assert.Equal(2, CapacityCalculator.FitGroup([8192, 8192], null, [4096, 2048, 2048], CapacityPlacement.Spread));
        // 12 GB free in total holds one 8 GB gamespace, and the 4 GB host can't take a second 4 GB vm
        Assert.Equal(1, CapacityCalculator.FitGroup([8192, 4096], null, [4096, 2048, 2048], CapacityPlacement.Spread));
    }

    [Fact]
    public void Fit_NoTemplatesIsUnlimited()
    {
        var fit = CapacityCalculator.Fit(new WorkspaceDemand(), Capacity(null, Node("a", 1024, 1024)), 5, 20, false);

        Assert.Null(fit.Fits);
        Assert.Null(fit.LimitedBy);
        Assert.True(fit.Sufficient);
    }

    [Fact]
    public void Fit_ClampsHeadroom()
    {
        var fit = CapacityCalculator.Fit(Demand(1024), Capacity(null, Node("a", 10240, 0)), 1, 150, false);

        Assert.Equal(90, fit.HeadroomPercent);
        Assert.Equal(1, fit.Fits);
    }
}
