// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TopoMojo.Api.Data;
using TopoMojo.Api.Models;
using User = TopoMojo.Api.Models.User;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// The HTTP harness itself: a request reaches the database of the test that sent it, through the
/// PostgreSQL context, and every credential the application accepts is accepted as the application
/// accepts it.
/// </summary>
public class HttpHarnessTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    [Fact]
    public void A_request_scoped_context_is_the_postgres_context_on_this_tests_database()
    {
        using var scope = Factory.Services.CreateScope();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        var request = new DefaultHttpContext();
        request.Request.Headers[TestSessions.HeaderName] = SessionId;
        accessor.HttpContext = request;

        try
        {
            var context = scope.ServiceProvider.GetRequiredService<TopoMojoDbContext>();

            Assert.IsType<TopoMojoDbContextPostgreSQL>(context);
            Assert.True(context.Database.IsNpgsql());
            Assert.Equal(
                Session.DatabaseName,
                new NpgsqlConnectionStringBuilder(context.Database.GetConnectionString()).Database);
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    [Fact]
    public async Task A_request_sees_the_rows_this_test_seeded()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var users = await Read<User[]>(await Client(admin).GetAsync("api/users", Ct));

        Assert.Equal([admin.Id], users.Select(u => u.Id));
    }

    [Fact]
    public async Task An_anonymous_request_is_refused()
    {
        var response = await Client().GetAsync("api/user", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task A_bearer_token_authenticates_as_its_subject()
    {
        var actor = await Actor().SeedAsync(Ct);

        var me = await Read<User>(await Client(actor).GetAsync("api/user", Ct));

        Assert.Equal(actor.Id, me.Id);
    }

    [Fact]
    public async Task A_bearer_token_authenticates_a_subject_that_is_not_a_guid()
    {
        var actor = await Actor().WithId($"user-{TestData.Short()}").SeedAsync(Ct);
        var client = NewClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, actor.Id);

        var me = await Read<User>(await client.GetAsync("api/user", Ct));

        Assert.Equal(actor.Id, me.Id);
    }

    [Fact]
    public async Task An_api_key_authenticates_as_its_owner()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var owner = await Actor().SeedAsync(Ct);
        var key = await Read<ApiKeyResult>(await Client(admin).PostAsync($"api/apikey/{owner.Id}", null, Ct));

        var me = await Read<User>(await ApiKeyClient(key.Value).GetAsync("api/user", Ct));

        Assert.Equal(owner.Id, me.Id);
    }

    [Fact]
    public async Task A_ticket_authenticates_once()
    {
        var actor = await Actor().SeedAsync(Ct);
        var ticket = await Read<OneTimeTicketResult>(await Client(actor).GetAsync("api/user/ticket", Ct));
        var client = NewClient();

        var first = await client.PostAsync($"api/user/login?access_token={ticket.Ticket}", null, Ct);
        var second = await client.PostAsync($"api/user/login?access_token={ticket.Ticket}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, first);
        await AssertStatus(HttpStatusCode.Unauthorized, second);
    }

    [Fact]
    public async Task The_console_cookie_authenticates_the_cookie_endpoints()
    {
        var actor = await Actor().SeedAsync(Ct);
        var login = await Client(actor).PostAsync("api/user/login", null, Ct);
        await AssertStatus(HttpStatusCode.OK, login);
        string cookie = MksCookie(login);
        Assert.NotNull(cookie);
        var client = NewClient();

        using var ping = new HttpRequestMessage(HttpMethod.Get, "api/user/ping");
        ping.Headers.Add("Cookie", cookie.Split(';')[0]);
        var response = await client.SendAsync(ping, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task A_bearer_header_that_is_not_a_test_token_is_refused()
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-ticket");

        var response = await client.GetAsync("api/user", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }
}
