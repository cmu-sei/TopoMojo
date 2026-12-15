// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;
using HypervisorVm = TopoMojo.Hypervisor.Vm;

namespace TopoMojo.Api.Tests.Features.Vm;

/// <summary>A host whose hypervisor is Proxmox-shaped.</summary>
public class ProxmoxVmFactory : TopoMojoAppFactory
{
    public ProxmoxVmFactory() : base(HypervisorFlavor.Proxmox)
    {
    }
}

/// <summary>The VM routes whose answer depends on the hypervisor being Proxmox.</summary>
public class ProxmoxVmTests(DatabaseFixture fixture, ProxmoxVmFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<ProxmoxVmFactory>
{
    /// <summary>Proxmox answers a VM it doesn't hold with a VM that has no id, rather than with null.</summary>
    [Fact]
    public async Task Load_of_a_vm_the_hypervisor_does_not_hold_answers_a_vm_with_no_id()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var vm = await Read<HypervisorVm>(await Client(admin).GetAsync($"api/vm/{TestData.NewId()}", Ct));

        Assert.Equal((null, HypervisorType.Proxmox), (vm.Id, vm.HypervisorType));
    }
}
