// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Threading.Tasks;
using TopoMojo.Api.Models;

namespace TopoMojo.Api.Tests.Support;

public abstract partial class ApiTestBase
{
    /// <summary>A one-time ticket issued to <paramref name="actor"/> by <c>GET api/user/ticket</c>.</summary>
    protected async Task<string> TicketFor(TestActor actor)
    {
        var result = await Read<OneTimeTicketResult>(await Client(actor).GetAsync("api/user/ticket", Ct));

        return result.Ticket;
    }
}
