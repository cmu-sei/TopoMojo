// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

public abstract partial class ApiTestBase
{
    /// <summary>
    /// A client whose bearer token names <paramref name="actor"/> and carries <paramref name="idpRoles"/> in
    /// the identity provider's roles claim (<c>realm_access.roles</c>, a JSON claim as the JWT handler
    /// gives it). A fresh client, so the role claim never leaks into <see cref="Client(TestActor)"/>.
    /// </summary>
    protected HttpClient UserClientWithIdpRoles(TestActor actor, params string[] idpRoles)
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, actor.Id);
        client.DefaultRequestHeaders.Add(TestAuthHandler.NameHeader, actor.Name);
        client.DefaultRequestHeaders.Add(
            TestAuthHandler.JsonClaimHeader,
            $"realm_access={JsonSerializer.Serialize(new { roles = idpRoles })}");

        return client;
    }

    /// <summary>A one-time ticket for <paramref name="actor"/>, from <c>GET api/user/ticket</c>.</summary>
    protected async Task<string> UserTicket(TestActor actor)
    {
        var result = await Read<OneTimeTicketResult>(await Client(actor).GetAsync("api/user/ticket", Ct));

        return result.Ticket;
    }

    /// <summary>An API key for <paramref name="owner"/>, issued by a fresh administrator.</summary>
    protected async Task<string> UserApiKey(TestActor owner)
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var key = await Read<ApiKeyResult>(await Client(admin).PostAsync($"api/apikey/{owner.Id}", null, Ct));

        return key.Value;
    }

    /// <summary>
    /// The MKS cookie <c>POST api/user/login</c> gives <paramref name="actor"/>, as the <c>name=value</c> pair a
    /// browser sends back. Logged in on a client of its own, so <see cref="Client(TestActor)"/> (which keeps
    /// cookies) does not start sending it.
    /// </summary>
    protected async Task<string> UserMksCookie(TestActor actor)
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, actor.Id);
        var login = await client.PostAsync("api/user/login", null, Ct);
        await AssertStatus(System.Net.HttpStatusCode.OK, login);
        string cookie = MksCookie(login);
        Assert.NotNull(cookie);

        return cookie.Split(';').First();
    }

    /// <summary>A fresh client that presents <paramref name="cookie"/> (from <see cref="UserMksCookie"/>) and nothing else.</summary>
    protected HttpClient CookieClient(string cookie)
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Add("Cookie", cookie);

        return client;
    }

    /// <summary>A fresh client that presents only <c>Authorization: &lt;scheme&gt; &lt;value&gt;</c>.</summary>
    protected HttpClient AuthorizationClient(string scheme, string value)
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(scheme, value);

        return client;
    }
}
