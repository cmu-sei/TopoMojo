// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;
using UserModel = TopoMojo.Api.Models.User;

namespace TopoMojo.Api.Tests.Features.Users;

/// <summary>
/// Which credentials each policy family accepts in practice. <c>MapControllers().RequireAuthorization()</c>
/// and the class-level <c>[Authorize]</c> add the default policy (bearer and API key) to every controller
/// route, and ASP.NET unions its schemes with the route's own policy, so a route accepts what both name.
/// One route stands for each family: <c>GET api/user</c> (default), <c>POST api/user/login</c> (AnyUser),
/// <c>GET api/users</c> (AdminOnly), <c>GET api/user/ping</c> and <c>POST api/user/logout</c> (Cookie),
/// <c>GET api/health/version</c> (anonymous).
/// </summary>
public class CredentialPolicyTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string Ping = "api/user/ping";
    private const string Login = "api/user/login";

    private Task<TestActor> Admin() => Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

    [Fact]
    public async Task A_default_route_accepts_an_api_key_in_the_authorization_header()
    {
        var owner = await Actor().SeedAsync(Ct);
        string key = await UserApiKey(owner);

        var me = await Read<UserModel>(await AuthorizationClient("ApiKey", key).GetAsync("api/user", Ct));

        Assert.Equal(owner.Id, me.Id);
    }

    [Fact]
    public async Task A_default_route_refuses_a_ticket()
    {
        var actor = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(actor);

        var response = await NewClient().GetAsync($"api/user?access_token={ticket}", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task A_default_route_refuses_the_console_cookie()
    {
        var actor = await Actor().SeedAsync(Ct);
        string cookie = await UserMksCookie(actor);

        var response = await CookieClient(cookie).GetAsync("api/user", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task A_default_route_refuses_an_unknown_api_key()
    {
        var response = await ApiKeyClient("not-a-key").GetAsync("api/user", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    /// <summary>A ticket cannot be traded for a fresh ticket, so a leaked one does not renew itself.</summary>
    [Fact]
    public async Task GetOneTimeTicket_refuses_a_ticket()
    {
        var actor = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(actor);

        var response = await NewClient().GetAsync($"api/user/ticket?access_token={ticket}", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task An_any_user_route_accepts_an_api_key()
    {
        var owner = await Actor().SeedAsync(Ct);
        string key = await UserApiKey(owner);

        var response = await ApiKeyClient(key).PostAsync(Login, null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task An_any_user_route_accepts_a_ticket_in_the_ticket_query_field()
    {
        var actor = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(actor);

        var response = await NewClient().PostAsync($"{Login}?Ticket={ticket}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task An_any_user_route_accepts_a_ticket_in_a_ticket_authorization_header()
    {
        var actor = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(actor);

        var response = await AuthorizationClient("Ticket", ticket).PostAsync(Login, null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task An_any_user_route_accepts_a_ticket_in_a_bearer_authorization_header()
    {
        var actor = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(actor);

        var response = await AuthorizationClient("Bearer", ticket).PostAsync(Login, null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task An_any_user_route_accepts_the_console_cookie()
    {
        var actor = await Actor().SeedAsync(Ct);
        string cookie = await UserMksCookie(actor);

        var response = await CookieClient(cookie).PostAsync(Login, null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task An_any_user_route_refuses_an_unknown_ticket()
    {
        var response = await NewClient().PostAsync($"{Login}?access_token={TestData.NewId()}", null, Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task An_any_user_route_refuses_no_credential()
    {
        var response = await Client().PostAsync(Login, null, Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task An_admin_route_accepts_an_administrators_api_key()
    {
        var admin = await Admin();
        string key = await UserApiKey(admin);

        var response = await ApiKeyClient(key).GetAsync("api/users", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task An_admin_route_refuses_an_administrators_ticket()
    {
        var admin = await Admin();
        string ticket = await UserTicket(admin);

        var response = await NewClient().GetAsync($"api/users?access_token={ticket}", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task An_admin_route_refuses_an_administrators_console_cookie()
    {
        var admin = await Admin();
        string cookie = await UserMksCookie(admin);

        var response = await CookieClient(cookie).GetAsync("api/users", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task An_admin_route_refuses_a_creators_api_key()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);
        string key = await UserApiKey(creator);

        await AssertForbidden(() => ApiKeyClient(key).GetAsync("api/users", Ct));
    }

    /// <summary>The cookie routes take the default policy's bearer token as well as the cookie.</summary>
    [Fact]
    public async Task A_cookie_route_accepts_a_bearer_token()
    {
        var actor = await Actor().SeedAsync(Ct);

        var response = await Client(actor).GetAsync(Ping, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    /// <summary>The cookie routes take the default policy's API key as well as the cookie.</summary>
    [Fact]
    public async Task A_cookie_route_accepts_an_api_key()
    {
        var owner = await Actor().SeedAsync(Ct);
        string key = await UserApiKey(owner);

        var response = await ApiKeyClient(key).GetAsync(Ping, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task A_cookie_route_refuses_a_ticket()
    {
        var actor = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(actor);

        var response = await NewClient().GetAsync($"{Ping}?access_token={ticket}", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task A_cookie_route_refuses_no_credential()
    {
        var response = await Client().GetAsync(Ping, Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }

    [Fact]
    public async Task Logout_with_a_bearer_token_clears_no_cookie()
    {
        var actor = await Actor().SeedAsync(Ct);

        var response = await NewClientFor(actor).PostAsync("api/user/logout", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Null(MksCookie(response));
    }

    [Fact]
    public async Task Logout_with_the_console_cookie_expires_it()
    {
        var actor = await Actor().SeedAsync(Ct);
        string cookie = await UserMksCookie(actor);

        var response = await CookieClient(cookie).PostAsync("api/user/logout", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Contains("expires=Thu, 01 Jan 1970", MksCookie(response));
    }

    [Fact]
    public async Task An_anonymous_route_answers_without_a_credential()
    {
        var response = await Client().GetAsync("api/health/version", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task An_anonymous_route_answers_an_unknown_api_key()
    {
        var response = await ApiKeyClient("not-a-key").GetAsync("api/health/version", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    /// <summary>
    /// A gamespace's grader key is accepted as an API key and authenticates as the gamespace itself: a caller
    /// with the gamespace's id, no user row, and the User role.
    /// </summary>
    [Fact]
    public async Task A_grader_key_authenticates_as_its_gamespace_with_the_user_role()
    {
        string graderKey = TestData.NewId();
        var workspace = TestData.Workspace();
        var gamespace = TestData.Gamespace(workspace, TestData.NewId(), graderKey: graderKey);
        await Seed(workspace, gamespace);

        var me = await Read<UserModel>(await ApiKeyClient(graderKey).GetAsync("api/user", Ct));

        Assert.Equal((gamespace.Id, UserRole.User), (me.Id, me.Role));
    }

    /// <summary>
    /// A request whose credentials name two different users is refused before the action runs, whatever
    /// their roles.
    /// </summary>
    [Fact]
    public async Task A_bearer_token_and_an_api_key_of_two_users_are_refused()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);
        var builder = await Actor().WithRole(UserRole.Builder).SeedAsync(Ct);
        string key = await UserApiKey(builder);
        var client = NewClientFor(creator);
        client.DefaultRequestHeaders.Add("x-api-key", key);

        await AssertForbidden(() => client.GetAsync("api/user", Ct));
    }

    [Fact]
    public async Task A_bearer_token_and_an_api_key_of_two_users_may_not_read_another_users_record()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);
        var builder = await Actor().WithRole(UserRole.Builder).SeedAsync(Ct);
        var other = await Actor().WithScope("private-scope").SeedAsync(Ct);
        string key = await UserApiKey(builder);
        var client = NewClientFor(creator);
        client.DefaultRequestHeaders.Add("x-api-key", key);

        await AssertForbidden(() => client.GetAsync($"api/user/{other.Id}", Ct));
    }

    [Fact]
    public async Task A_bearer_token_and_an_api_key_of_one_user_are_accepted()
    {
        var owner = await Actor().SeedAsync(Ct);
        string key = await UserApiKey(owner);
        var client = NewClientFor(owner);
        client.DefaultRequestHeaders.Add("x-api-key", key);

        var me = await Read<UserModel>(await client.GetAsync("api/user", Ct));

        Assert.Equal(owner.Id, me.Id);
    }

    /// <summary>The UI sends its bearer token and the console cookie together on gamespace and VM calls.</summary>
    [Fact]
    public async Task A_bearer_token_and_the_console_cookie_of_one_user_load_its_gamespace()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        string cookie = await UserMksCookie(player);
        var client = NewClientFor(player);
        client.DefaultRequestHeaders.Add("Cookie", cookie);

        var response = await client.GetAsync($"api/gamespace/{gamespace.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    /// <summary>Refused even when each user alone may load the gamespace.</summary>
    [Fact]
    public async Task A_bearer_token_and_the_console_cookie_of_two_users_are_refused_on_a_gamespace()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        var other = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        string cookie = await UserMksCookie(other);
        var client = NewClientFor(player);
        client.DefaultRequestHeaders.Add("Cookie", cookie);

        await AssertForbidden(() => client.GetAsync($"api/gamespace/{gamespace.Id}", Ct), gamespace.Id);
    }

    /// <summary>Login sets aside only the cookie: a ticket and a bearer token of two users are still refused.</summary>
    [Fact]
    public async Task Login_refuses_a_ticket_and_a_bearer_token_of_two_users()
    {
        var actor = await Actor().SeedAsync(Ct);
        var other = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(actor);
        var client = NewClientFor(other);

        var response = await client.PostAsync($"{Login}?access_token={ticket}", null, Ct);

        await AssertStatus(HttpStatusCode.Forbidden, response);
        Assert.Null(MksCookie(response));
    }

    /// <summary>
    /// A browser still holding one user's console cookie can log in with another user's ticket; the new
    /// cookie is the ticket user's.
    /// </summary>
    [Fact]
    public async Task Login_with_a_ticket_replaces_another_users_console_cookie()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        var other = await Actor().SeedAsync(Ct);
        string ticket = await UserTicket(player);
        var client = CookieClient(await UserMksCookie(other));

        var login = await client.PostAsync($"{Login}?access_token={ticket}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, login);
        await AssertCookieLoadsGamespace(login, gamespace.Id);
    }

    [Fact]
    public async Task Login_with_a_bearer_token_replaces_another_users_console_cookie()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        var other = await Actor().SeedAsync(Ct);
        var client = NewClientFor(player);
        client.DefaultRequestHeaders.Add("Cookie", await UserMksCookie(other));

        var login = await client.PostAsync(Login, null, Ct);

        await AssertStatus(HttpStatusCode.OK, login);
        await AssertCookieLoadsGamespace(login, gamespace.Id);
    }

    /// <summary>
    /// The cookie <paramref name="login"/> set, alone, loads <paramref name="gamespaceId"/>, which only its
    /// player may load.
    /// </summary>
    private async Task AssertCookieLoadsGamespace(System.Net.Http.HttpResponseMessage login, string gamespaceId)
    {
        string cookie = MksCookie(login);
        Assert.NotNull(cookie);

        var response = await CookieClient(cookie.Split(';')[0]).GetAsync($"api/gamespace/{gamespaceId}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    /// <summary>A fresh client with <paramref name="actor"/>'s bearer token only.</summary>
    private System.Net.Http.HttpClient NewClientFor(TestActor actor)
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, actor.Id);
        client.DefaultRequestHeaders.Add(TestAuthHandler.NameHeader, actor.Name);

        return client;
    }
}
