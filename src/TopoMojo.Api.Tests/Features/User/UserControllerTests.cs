// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;
using UserModel = TopoMojo.Api.Models.User;

namespace TopoMojo.Api.Tests.Features.Users;

/// <summary>What the <c>UserController</c> routes store, return and refuse, for callers the gates admit.</summary>
public class UserControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private Task<TestActor> Admin() => Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

    private Task<Data.User> Stored(string id) => ReadBack(db => db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, Ct));

    private async Task<string[]> ListedNames(TestActor admin, string query) =>
        [.. (await Read<UserModel[]>(await Client(admin).GetAsync($"api/users?{query}", Ct))).Select(u => u.Name)];

    [Fact]
    public async Task ListUsers_shows_a_disabled_user_with_an_idp_role_as_disabled()
    {
        var admin = await Admin();
        string term = TestData.Short();
        var disabled = await Actor().WithName($"Disabled {term}").WithRole(UserRole.Disabled).WithIdpRole(UserRole.Administrator).SeedAsync(Ct);

        var users = await Read<UserModel[]>(await Client(admin).GetAsync($"api/users?term={term}", Ct));

        Assert.Equal((disabled.Id, UserRole.Disabled), (Assert.Single(users).Id, users[0].Role));
    }

    [Theory]
    [InlineData(UserRole.Administrator)]
    [InlineData(UserRole.Creator)]
    [InlineData(UserRole.Observer)]
    [InlineData(UserRole.Builder)]
    public async Task ListUsers_role_filters_leave_out_a_disabled_user_with_that_idp_role(UserRole idpRole)
    {
        var admin = await Admin();
        string term = TestData.Short();
        await Actor().WithName($"Disabled {term}").WithRole(UserRole.Disabled).WithIdpRole(idpRole).SeedAsync(Ct);

        var names = await ListedNames(admin, $"term={term}&filter={idpRole.ToString().ToLower()}");

        Assert.Empty(names);
    }

    [Fact]
    public async Task ListUsers_finds_a_term_in_the_name_or_at_the_start_of_the_id()
    {
        var admin = await Admin();
        string term = TestData.Short();
        await Actor().WithName($"Name {term}").SeedAsync(Ct);
        await Actor().WithId($"{term}-id").WithName("By id").SeedAsync(Ct);
        await Actor().WithId($"x-{term}").WithName("Not by id").SeedAsync(Ct);

        var names = await ListedNames(admin, $"term={term}");

        Assert.Equal(["By id", $"Name {term}"], names);
    }

    /// <summary>The scope filter matches part of a scope token: <c>blue</c> finds <c>lightblue</c>.</summary>
    [Fact]
    public async Task ListUsers_scope_filter_matches_part_of_a_scope()
    {
        var admin = await Admin();
        await Actor().WithName("Light").WithScope("lightblue").SeedAsync(Ct);
        await Actor().WithName("Red").WithScope("red").SeedAsync(Ct);

        var names = await ListedNames(admin, "scope=blue");

        Assert.Equal(["Light"], names);
    }

    [Fact]
    public async Task ListUsers_administrator_filter_includes_an_idp_administrator()
    {
        var admin = await Actor().WithName("App admin").WithRole(UserRole.Administrator).SeedAsync(Ct);
        await Actor().WithName("Idp admin").WithIdpRole(UserRole.Administrator).SeedAsync(Ct);
        await Actor().WithName("Plain").SeedAsync(Ct);

        var names = await ListedNames(admin, "filter=administrator");

        Assert.Equal(["App admin", "Idp admin"], names);
    }

    [Fact]
    public async Task ListUsers_observer_filter_leaves_out_an_observer_whose_idp_role_is_creator()
    {
        var admin = await Admin();
        await Actor().WithName("Observer").WithRole(UserRole.Observer).SeedAsync(Ct);
        await Actor().WithName("Promoted").WithRole(UserRole.Observer).WithIdpRole(UserRole.Creator).SeedAsync(Ct);

        var names = await ListedNames(admin, "filter=observer");

        Assert.Equal(["Observer"], names);
    }

    /// <summary>The role filters list by effective role, the stronger of the app and identity-provider roles.</summary>
    [Fact]
    public async Task ListUsers_creator_filter_includes_a_creator_whose_idp_role_is_builder()
    {
        var admin = await Admin();
        await Actor().WithName("Creator").WithRole(UserRole.Creator).SeedAsync(Ct);
        await Actor().WithName("Idp builder").WithRole(UserRole.Creator).WithIdpRole(UserRole.Builder).SeedAsync(Ct);

        var names = await ListedNames(admin, "filter=creator");

        Assert.Equal(["Creator", "Idp builder"], names);
    }

    /// <summary>A creator whose identity-provider role is Administrator is an administrator, listed as one.</summary>
    [Fact]
    public async Task ListUsers_creator_filter_leaves_out_a_creator_whose_idp_role_is_administrator()
    {
        var admin = await Admin();
        string term = TestData.Short();
        await Actor().WithName($"Idp admin {term}").WithRole(UserRole.Creator).WithIdpRole(UserRole.Administrator).SeedAsync(Ct);

        Assert.Empty(await ListedNames(admin, $"term={term}&filter=creator"));
        Assert.Equal([$"Idp admin {term}"], await ListedNames(admin, $"term={term}&filter=administrator"));
    }

    [Fact]
    public async Task ListUsers_builder_filter_includes_a_builder_whose_idp_role_is_user()
    {
        var admin = await Admin();
        await Actor().WithName("Builder").WithRole(UserRole.Builder).SeedAsync(Ct);
        await Actor().WithName("Idp user").WithRole(UserRole.Builder).WithIdpRole(UserRole.User).SeedAsync(Ct);

        var names = await ListedNames(admin, "filter=builder");

        Assert.Equal(["Builder", "Idp user"], names);
    }

    [Theory]
    [InlineData(UserRole.Observer)]
    [InlineData(UserRole.Creator)]
    [InlineData(UserRole.Administrator)]
    public async Task ListUsers_builder_filter_leaves_out_a_builder_whose_idp_role_is_stronger(UserRole idpRole)
    {
        var admin = await Admin();
        string term = TestData.Short();
        await Actor().WithName($"Promoted {term}").WithRole(UserRole.Builder).WithIdpRole(idpRole).SeedAsync(Ct);

        Assert.Empty(await ListedNames(admin, $"term={term}&filter=builder"));
    }

    [Fact]
    public async Task ListUsers_service_account_filter_lists_only_service_accounts()
    {
        var admin = await Admin();
        await Actor().WithName("Service").AsServiceAccount($"svc-{TestData.Short()}").SeedAsync(Ct);

        var names = await ListedNames(admin, "isServiceAccount=true");

        Assert.Equal(["Service"], names);
    }

    /// <summary>
    /// Paging is applied before the name order, so which of the matching users a page holds is up to the
    /// database; only the page size is fixed.
    /// </summary>
    [Fact]
    public async Task ListUsers_take_limits_the_page_to_that_many_matching_users()
    {
        var admin = await Admin();
        string term = TestData.Short();
        await Actor().WithName($"Zed {term}").SeedAsync(Ct);
        await Actor().WithName($"Abe {term}").SeedAsync(Ct);

        var names = await ListedNames(admin, $"term={term}&take=1");

        Assert.Contains(Assert.Single(names), new[] { $"Zed {term}", $"Abe {term}" });
    }

    [Fact]
    public async Task ListUsers_answers_the_effective_role_and_the_app_role()
    {
        var admin = await Admin();
        string term = TestData.Short();
        await Actor().WithName($"Idp {term}").WithRole(UserRole.Builder).WithIdpRole(UserRole.Creator).SeedAsync(Ct);

        var users = await Read<UserModel[]>(await Client(admin).GetAsync($"api/users?term={term}", Ct));

        var user = Assert.Single(users);
        Assert.Equal((UserRole.Creator, UserRole.Builder, (UserRole?)UserRole.Creator), (user.Role, user.AppRole, user.LastIdpAssignedRole));
    }

    [Fact]
    public async Task ListAllScopes_splits_on_spaces_commas_and_semicolons_without_repeats()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).WithScope("blue red").SeedAsync(Ct);
        await Actor().WithScope("red,green;blue").SeedAsync(Ct);

        var scopes = await Read<string[]>(await Client(admin).GetAsync("api/user/scopes", Ct));

        Assert.Equal(["blue", "green", "red"], scopes.Order());
    }

    /// <summary>A caller's own id is answered with the caller as the claims describe it, row or not.</summary>
    [Fact]
    public async Task LoadUser_of_the_caller_answers_an_unregistered_caller()
    {
        var stranger = await Actor().Unregistered().WithName("Stranger").SeedAsync(Ct);

        var me = await Read<UserModel>(await Client(stranger).GetAsync($"api/user/{stranger.Id}", Ct));

        Assert.Equal((stranger.Id, "Stranger"), (me.Id, me.Name));
    }

    /// <summary><c>me</c> is taken as a user id, not as the caller.</summary>
    [Fact]
    public async Task LoadUser_me_is_forbidden_for_a_plain_user()
    {
        var user = await Actor().SeedAsync(Ct);

        await AssertForbidden(() => Client(user).GetAsync("api/user/me", Ct));
    }

    [Fact]
    public async Task LoadUser_of_an_unknown_id_answers_an_administrator_with_no_content()
    {
        var admin = await Admin();

        var response = await Client(admin).GetAsync($"api/user/{Guid.NewGuid()}", Ct);

        await AssertStatus(HttpStatusCode.NoContent, response);
    }

    [Fact]
    public async Task LoadUserWorkspaces_of_an_unknown_user_is_not_found()
    {
        var admin = await Admin();

        var response = await Client(admin).GetAsync($"api/user/{Guid.NewGuid()}/workspaces", Ct);

        await AssertValidationProblem("id", "ResourceNotFound", response);
    }

    [Fact]
    public async Task AddOrUpdateUser_creates_a_user_with_every_field_given()
    {
        var admin = await Admin();
        string id = Guid.NewGuid().ToString();

        await AssertStatus(HttpStatusCode.OK, await Client(admin).PostAsync("api/user", Body(new ChangedUser
        {
            Id = id,
            Name = "New User",
            Scope = "blue",
            WorkspaceLimit = 1,
            GamespaceLimit = 2,
            GamespaceMaxMinutes = 30,
            GamespaceCleanupGraceMinutes = 4,
            ServiceAccountClientId = "svc-new",
            Role = UserRole.Observer
        }), Ct));

        var stored = await Stored(id);
        Assert.Equal(
            ("New User", "blue", 1, 2, 30, 4, "svc-new", UserRole.Observer),
            (stored.Name, stored.Scope, stored.WorkspaceLimit, stored.GamespaceLimit, stored.GamespaceMaxMinutes,
                stored.GamespaceCleanupGraceMinutes, stored.ServiceAccountClientId, stored.Role));
    }

    [Fact]
    public async Task AddOrUpdateUser_without_an_id_creates_a_user_with_a_new_id()
    {
        var admin = await Admin();

        var created = await Read<UserModel>(await Client(admin).PostAsync("api/user", Body(new ChangedUser { Name = "No Id" }), Ct));

        Assert.True(Guid.TryParse(created.Id, out _));
        Assert.Equal("No Id", (await Stored(created.Id)).Name);
    }

    /// <summary>An update maps every field of the body, so a field left out is cleared.</summary>
    [Fact]
    public async Task AddOrUpdateUser_update_clears_the_fields_the_body_leaves_out()
    {
        var admin = await Admin();
        var user = await Actor().WithScope("blue").WithWorkspaceLimit(3).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(admin).PostAsync("api/user", Body(new ChangedUser { Id = user.Id, Name = user.Name, Role = UserRole.Creator }), Ct));

        var stored = await Stored(user.Id);
        Assert.Equal((UserRole.Creator, (string)null, 0), (stored.Role, stored.Scope, stored.WorkspaceLimit));
    }

    [Fact]
    public async Task AddOrUpdateUser_lets_an_administrator_make_another_administrator()
    {
        var admin = await Admin();
        var user = await Actor().SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(admin).PostAsync("api/user", Body(new ChangedUser { Id = user.Id, Name = user.Name, Role = UserRole.Administrator }), Ct));

        Assert.Equal(UserRole.Administrator, (await Stored(user.Id)).Role);
    }

    /// <summary>A user with no name is answered with a 500 and not stored.</summary>
    [Fact]
    public async Task AddOrUpdateUser_without_a_name_answers_a_server_error()
    {
        var admin = await Admin();
        string id = Guid.NewGuid().ToString();

        var response = await Client(admin).PostAsync("api/user", Body(new ChangedUser { Id = id }), Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Null(await Stored(id));
    }

    /// <summary>A service account client id another user holds is answered with a 500 and not stored.</summary>
    [Fact]
    public async Task AddOrUpdateUser_with_a_service_account_client_id_already_taken_answers_a_server_error()
    {
        var admin = await Admin();
        string clientId = $"svc-{TestData.Short()}";
        await Actor().AsServiceAccount(clientId).SeedAsync(Ct);
        var user = await Actor().SeedAsync(Ct);

        var response = await Client(admin).PostAsync("api/user", Body(new ChangedUser { Id = user.Id, Name = user.Name, ServiceAccountClientId = clientId }), Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.Null((await Stored(user.Id)).ServiceAccountClientId);
    }

    [Fact]
    public async Task DeleteUser_removes_the_users_api_keys()
    {
        var user = await Actor().SeedAsync(Ct);
        await UserApiKey(user);

        await AssertStatus(HttpStatusCode.OK, await Client(user).DeleteAsync($"api/user/{user.Id}", Ct));

        Assert.False(await ReadBack(db => db.ApiKeys.AnyAsync(k => k.UserId == user.Id, Ct)));
    }

    [Fact]
    public async Task DeleteUser_leaves_the_users_workspace_memberships()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var user = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        var admin = await Admin();

        await AssertStatus(HttpStatusCode.OK, await Client(admin).DeleteAsync($"api/user/{user.Id}", Ct));

        Assert.True(await ReadBack(db => db.Workers.AnyAsync(w => w.SubjectId == user.Id && w.WorkspaceId == workspace.Id, Ct)));
    }

    /// <summary>A deleted user who signs in again still edits the workspaces it worked on.</summary>
    [Fact]
    public async Task DeleteUser_leaves_a_deleted_user_able_to_load_its_workspace()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var user = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        var admin = await Admin();

        await AssertStatus(HttpStatusCode.OK, await Client(admin).DeleteAsync($"api/user/{user.Id}", Ct));

        await AssertStatus(HttpStatusCode.OK, await Client(user).GetAsync($"api/workspace/{workspace.Id}", Ct));
    }

    [Fact]
    public async Task DeleteUser_of_an_unknown_id_is_not_found()
    {
        var admin = await Admin();

        var response = await Client(admin).DeleteAsync($"api/user/{Guid.NewGuid()}", Ct);

        await AssertValidationProblem("id", "ResourceNotFound", response);
    }

    [Fact]
    public async Task IsWorker_is_true_for_a_user_with_a_workspace_limit()
    {
        var caller = await Actor().SeedAsync(Ct);
        var user = await Actor().WithWorkspaceLimit(1).SeedAsync(Ct);

        Assert.True(await Read<bool>(await Client(caller).GetAsync($"api/user/{user.Id}/worker", Ct)));
    }

    [Fact]
    public async Task IsWorker_is_true_for_a_user_on_a_workspace()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var caller = await Actor().SeedAsync(Ct);
        var user = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        Assert.True(await Read<bool>(await Client(caller).GetAsync($"api/user/{user.Id}/worker", Ct)));
    }

    [Fact]
    public async Task IsWorker_is_false_for_a_plain_user()
    {
        var caller = await Actor().SeedAsync(Ct);
        var user = await Actor().SeedAsync(Ct);

        Assert.False(await Read<bool>(await Client(caller).GetAsync($"api/user/{user.Id}/worker", Ct)));
    }

    [Fact]
    public async Task GetUserKeys_answers_ids_and_names_without_hashes()
    {
        var owner = await Actor().SeedAsync(Ct);
        await UserApiKey(owner);
        var admin = await Actor().WithRole(UserRole.Administrator).WithName("Key Lister").SeedAsync(Ct);

        var response = await Client(admin).GetAsync($"api/user/{owner.Id}/keys", Ct);

        string body = await response.Content.ReadAsStringAsync(Ct);
        string hash = await ReadBack(db => db.ApiKeys.Where(k => k.UserId == owner.Id).Select(k => k.Hash).SingleAsync(Ct));
        Assert.DoesNotContain(hash, body);
        Assert.Single(await Read<ApiKey[]>(response));
    }

    [Fact]
    public async Task CreateUserKey_names_the_key_after_the_administrator_who_made_it()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).WithName("Key Maker").SeedAsync(Ct);
        var owner = await Actor().SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(admin).PostAsync($"api/apikey/{owner.Id}", null, Ct));

        Assert.Equal("Key Maker", await ReadBack(db => db.ApiKeys.Where(k => k.UserId == owner.Id).Select(k => k.Name).SingleAsync(Ct)));
    }

    [Fact]
    public async Task CreateUserKey_for_an_unknown_user_is_not_found()
    {
        var admin = await Admin();

        var response = await Client(admin).PostAsync($"api/apikey/{Guid.NewGuid()}", null, Ct);

        await AssertValidationProblem("id", "ResourceNotFound", response);
    }

    [Fact]
    public async Task DeleteUserKey_of_an_unknown_key_succeeds()
    {
        var admin = await Admin();

        var response = await Client(admin).DeleteAsync($"api/apikey/{TestData.NewId()}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    /// <summary>The first user to register in an empty user table is made an Administrator.</summary>
    [Fact]
    public async Task RegisterUser_makes_the_first_user_an_administrator()
    {
        var first = await Actor().Unregistered().SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(first).PostAsync("api/user/register", null, Ct));

        Assert.Equal(UserRole.Administrator, (await Stored(first.Id)).Role);
    }

    [Fact]
    public async Task RegisterUser_stores_a_later_user_as_a_user_with_the_default_limits()
    {
        await Actor().SeedAsync(Ct);
        var later = await Actor().Unregistered().WithName("Later User").SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(later).PostAsync("api/user/register", null, Ct));

        var stored = await Stored(later.Id);
        Assert.Equal(("Later User", UserRole.User, 0, 0), (stored.Name, stored.Role, stored.WorkspaceLimit, stored.GamespaceLimit));
    }

    [Fact]
    public async Task RegisterUser_sets_the_console_cookie()
    {
        var caller = await Actor().SeedAsync(Ct);

        var response = await Client(caller).PostAsync("api/user/register", null, Ct);

        Assert.StartsWith("topomojo.mks=", MksCookie(response));
    }

    /// <summary>The name stored for a registered user is kept; the claims carry the stored name, not the token's.</summary>
    [Fact]
    public async Task RegisterUser_keeps_the_stored_name_of_a_registered_user()
    {
        var user = await Actor().WithName("Stored Name").SeedAsync(Ct);
        var client = NewClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, user.Id);
        client.DefaultRequestHeaders.Add(TestAuthHandler.NameHeader, "Token Name");

        await AssertStatus(HttpStatusCode.OK, await client.PostAsync("api/user/register", null, Ct));

        Assert.Equal("Stored Name", (await Stored(user.Id)).Name);
    }

    [Fact]
    public async Task RegisterUser_stores_a_name_with_nothing_before_the_at_sign_as_anonymous()
    {
        await Actor().SeedAsync(Ct);
        var caller = await Actor().Unregistered().WithName("@example.test").SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(caller).PostAsync("api/user/register", null, Ct));

        Assert.Equal("Anonymous", (await Stored(caller.Id)).Name);
    }

    [Fact]
    public async Task GetOneTimeTicket_answers_a_ticket_of_32_hex_characters()
    {
        var actor = await Actor().SeedAsync(Ct);

        var ticket = await Read<OneTimeTicketResult>(await Client(actor).GetAsync("api/user/ticket", Ct));

        Assert.Matches("^[0-9a-f]{32}$", ticket.Ticket);
    }

    [Fact]
    public async Task A_ticket_authenticates_as_the_user_it_was_issued_to()
    {
        var (_, gamespace) = await SeedGamespace();
        var actor = await Actor().WithRole(UserRole.Creator).PlayerOn(gamespace.Id).SeedAsync(Ct);
        string ticket = await UserTicket(actor);

        var response = await NewClient().PostAsync($"api/user/login?access_token={ticket}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        string cookie = MksCookie(response);
        Assert.NotNull(cookie);
        var state = await Read<GameState>(await CookieClient(cookie.Split(';').First()).GetAsync($"api/gamespace/{gamespace.Id}", Ct));
        Assert.Equal(gamespace.Id, state.Id);
    }

    [Fact]
    public async Task GetAppVersionInfo_answers_no_version_info_when_none_is_set()
    {
        // The route reads the process's own COMMIT variable, which the host can't be given apart from it.
        Assert.SkipWhen(Environment.GetEnvironmentVariable("COMMIT") is not null, "COMMIT is set for this test run.");
        var actor = await Actor().SeedAsync(Ct);

        var info = await Read<AppVersionInfo>(await Client(actor).GetAsync("api/version", Ct));

        Assert.Equal("no version info provided", info.Commit);
    }
}
