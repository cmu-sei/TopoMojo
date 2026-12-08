// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using TopoMojo.Hypervisor;

namespace TopoMojo.Api.Tests.Support;

public static partial class TestData
{
    /// <summary>A console the hypervisor answers for a VM: an MKS url on an internal host.</summary>
    public static VmConsole VmConsole(Vm vm, string url) => new()
    {
        Id = vm.Id,
        Name = vm.Name,
        IsolationId = vm.Name.Split('#')[^1],
        Url = url,
        Ticket = "ticket",
        State = vm.State
    };
}
