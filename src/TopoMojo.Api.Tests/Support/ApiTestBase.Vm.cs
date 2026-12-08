// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using TopoMojo.Api.Extensions;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

public abstract partial class ApiTestBase
{
    /// <summary>
    /// The hypervisor calls about <paramref name="vm"/> (its id, its name or its isolation tag) other than
    /// the <c>Load</c> the VM gates make to read a bare id's tag. A refused request leaves none.
    /// </summary>
    protected HypervisorCall[] VmCallsBeyondLookup(Vm vm) =>
    [
        .. Hypervisor.Calls.Where(c =>
            c.Method != nameof(IHypervisorService.Load) &&
            (c.Mentions(vm.Id) || c.Mentions(vm.Name) || c.Mentions(vm.Name.Tag())))
    ];

    /// <summary>
    /// A VM near miss: 403 from <c>Forbid()</c>, no row written, and no hypervisor call about
    /// <paramref name="vm"/> beyond the gate's own lookup.
    /// </summary>
    protected async Task<HttpResponseMessage> AssertVmForbidden(Func<Task<HttpResponseMessage>> request, Vm vm)
    {
        var response = await AssertForbidden(request);
        Assert.Empty(VmCallsBeyondLookup(vm));

        return response;
    }
}
