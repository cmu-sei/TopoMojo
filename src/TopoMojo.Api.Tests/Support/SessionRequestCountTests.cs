// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using TopoMojo.Api.Hubs;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// The server counts a test's running requests, a hub connection included, which is what lets teardown
/// wait for the server's disconnect before the test's database is released.
/// </summary>
public class SessionRequestCountTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    [Fact]
    public async Task An_open_connection_is_counted_under_its_session()
    {
        var actor = await Actor().SeedAsync(Ct);
        await using var hub = HubConnectionFor($"hub?access_token={await UserTicket(actor)}");

        await hub.StartAsync(Ct);

        Assert.Equal(1, Factory.Sessions.Running(Guid.Parse(SessionId)));
    }

    /// <summary>
    /// The server's disconnect work (leaving the channel, dropping the connection from the hub cache) is done
    /// by the time the session is idle, so teardown that waits for idle waits for it.
    /// </summary>
    [Fact]
    public async Task A_closed_connection_is_no_longer_counted_once_the_server_has_disconnected_it()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var actor = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        var hub = HubConnectionFor($"hub?access_token={await UserTicket(actor)}");
        await hub.StartAsync(Ct);
        await hub.InvokeAsync("Listen", workspace.Id, Ct);
        var cache = Factory.Services.GetRequiredService<HubCache>();
        Assert.Contains(cache.Connections.Values, c => c.ProfileId == actor.Id);

        await hub.DisposeAsync();
        await Factory.Sessions.WhenIdle(Guid.Parse(SessionId), Ct);

        Assert.Equal(0, Factory.Sessions.Running(Guid.Parse(SessionId)));
        Assert.DoesNotContain(cache.Connections.Values, c => c.ProfileId == actor.Id);
    }
}
