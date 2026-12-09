// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Threading.Tasks;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// The server counts a test's running requests, a hub connection included, which is what lets teardown
/// wait for the server's disconnect before the test's database is released.
/// </summary>
public class SessionRequestRecorderTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    [Fact]
    public async Task An_open_connection_is_counted_under_its_session()
    {
        var actor = await Actor().SeedAsync(Ct);
        await using var hub = HubConnectionFor($"?access_token={await TicketFor(actor)}");

        await hub.StartAsync(Ct);

        Assert.Equal(1, Factory.SessionRequests.Running(SessionId));
    }

    [Fact]
    public async Task A_closed_connection_is_no_longer_counted_once_the_server_has_disconnected_it()
    {
        var actor = await Actor().SeedAsync(Ct);
        var hub = HubConnectionFor($"?access_token={await TicketFor(actor)}");
        await hub.StartAsync(Ct);

        await hub.DisposeAsync();
        await Factory.SessionRequests.WhenClosed(SessionId, Ct);

        Assert.Equal(0, Factory.SessionRequests.Running(SessionId));
    }
}
