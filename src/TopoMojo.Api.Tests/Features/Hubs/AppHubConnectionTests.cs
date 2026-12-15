// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Hubs;

/// <summary>
/// Who may open a connection to <c>/hub</c>. <c>AppHub</c> declares <c>TicketOnlyPolicy</c>, and
/// <c>MapHub("/hub").RequireAuthorization()</c> adds the default policy, so the connection's schemes are
/// the union of the two: ticket, bearer token and API key.
/// </summary>
public class AppHubConnectionTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    [Fact]
    public async Task A_ticket_in_the_query_string_opens_a_connection()
    {
        var actor = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(actor);
        await using var hub = HubConnectionFor($"hub?access_token={ticket}");

        await hub.StartAsync(Ct);

        Assert.Equal(HubConnectionState.Connected, hub.State);
    }

    [Fact]
    public async Task A_connection_without_a_credential_is_refused()
    {
        await using var hub = HubConnectionFor("hub");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => hub.StartAsync(Ct));

        Assert.Contains("401", error.Message);
    }

    /// <summary>A ticket is spent by the request that presents it, so a second connection with it is refused.</summary>
    [Fact]
    public async Task A_ticket_already_spent_is_refused()
    {
        var actor = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(actor);
        await using (var first = HubConnectionFor($"hub?access_token={ticket}"))
            await first.StartAsync(Ct);
        await using var second = HubConnectionFor($"hub?access_token={ticket}");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => second.StartAsync(Ct));

        Assert.Contains("401", error.Message);
    }

    [Fact]
    public async Task A_ticket_nobody_issued_is_refused()
    {
        await using var hub = HubConnectionFor($"hub?access_token={TestData.NewId()}");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => hub.StartAsync(Ct));

        Assert.Contains("401", error.Message);
    }

    /// <summary>The default policy the mapping adds lets a bearer token open a connection too.</summary>
    [Fact]
    public async Task A_bearer_token_opens_a_connection()
    {
        var actor = await Actor().SeedAsync(Ct);
        await using var hub = HubConnectionFor("hub", (TestAuthHandler.UserHeader, actor.Id), (TestAuthHandler.NameHeader, actor.Name));

        await hub.StartAsync(Ct);

        Assert.Equal(HubConnectionState.Connected, hub.State);
    }

    /// <summary>The default policy the mapping adds lets an API key open a connection too.</summary>
    [Fact]
    public async Task An_api_key_opens_a_connection()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var owner = await Actor().SeedAsync(Ct);
        var key = await Read<ApiKeyResult>(await Client(admin).PostAsync($"api/apikey/{owner.Id}", null, Ct));
        await using var hub = HubConnectionFor("hub", ("x-api-key", key.Value));

        await hub.StartAsync(Ct);

        Assert.Equal(HubConnectionState.Connected, hub.State);
    }

    /// <summary>
    /// A ticket issued before its user was disabled: the claims transformation refuses the user, and the
    /// upgrade request is answered 400 <c>UserDisabled</c>.
    /// </summary>
    [Fact]
    public async Task A_ticket_of_a_disabled_user_is_refused()
    {
        var disabled = await Actor().WithRole(UserRole.Disabled).SeedAsync(Ct);
        string ticket = TestData.NewId();
        await SeedTicket(ticket, disabled);
        await using var hub = HubConnectionFor($"hub?access_token={ticket}");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => hub.StartAsync(Ct));

        Assert.Contains("400", error.Message);
    }

    /// <summary>Writes a ticket into the host's distributed cache the way <c>GET api/user/ticket</c> does.</summary>
    private async Task SeedTicket(string ticket, TestActor actor)
    {
        var cache = Factory.Services.GetRequiredService<IDistributedCache>();

        await cache.SetStringAsync($"{TicketAuthentication.TicketCachePrefix}{ticket}", $"{actor.Id}#{actor.Name}", Ct);
    }
}
