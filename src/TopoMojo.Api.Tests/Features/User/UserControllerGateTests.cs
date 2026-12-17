// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;
using UserModel = TopoMojo.Api.Models.User;

namespace TopoMojo.Api.Tests.Features.Users;

/// <summary>
/// Who may call each <c>UserController</c> route. An allowed case holds exactly what the gate asks (the
/// Administrator role, or being the user the route names); its near miss is one step short (a Creator, or
/// another user).
/// </summary>
public class UserControllerGateTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private sealed record IdOnly(string Id);

    private Task<TestActor> Admin() => Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

    private Task<TestActor> Creator() => Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

    [Fact]
    public async Task ListUsers_is_allowed_for_an_administrator()
    {
        var admin = await Admin();

        var users = await Read<UserModel[]>(await Client(admin).GetAsync("api/users", Ct));

        Assert.Contains(admin.Id, users.Select(u => u.Id));
    }

    [Fact]
    public async Task ListUsers_is_forbidden_for_a_creator()
    {
        var creator = await Creator();

        await AssertForbidden(() => Client(creator).GetAsync("api/users", Ct));
    }

    [Fact]
    public async Task ListAllScopes_is_allowed_for_an_administrator()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).WithScope("gate-scope").SeedAsync(Ct);

        var scopes = await Read<string[]>(await Client(admin).GetAsync("api/user/scopes", Ct));

        Assert.Equal(["gate-scope"], scopes);
    }

    [Fact]
    public async Task ListAllScopes_is_forbidden_for_a_creator()
    {
        var creator = await Actor().WithRole(UserRole.Creator).WithScope("gate-scope").SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).GetAsync("api/user/scopes", Ct));
    }

    [Fact]
    public async Task LoadUser_of_another_user_is_allowed_for_an_administrator()
    {
        var admin = await Admin();
        var other = await Actor().SeedAsync(Ct);

        var loaded = await Read<UserModel>(await Client(admin).GetAsync($"api/user/{other.Id}", Ct));

        Assert.Equal(other.Id, loaded.Id);
    }

    [Fact]
    public async Task LoadUser_of_another_user_is_forbidden_for_a_creator()
    {
        var creator = await Creator();
        var other = await Actor().SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).GetAsync($"api/user/{other.Id}", Ct));
    }

    [Fact]
    public async Task LoadUserWorkspaces_is_allowed_for_the_user_it_names()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var user = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);

        var workspaces = await Read<IdOnly[]>(await Client(user).GetAsync($"api/user/{user.Id}/workspaces", Ct));

        Assert.Equal([workspace.Id], workspaces.Select(w => w.Id));
    }

    [Fact]
    public async Task LoadUserWorkspaces_is_allowed_for_an_administrator_on_another_user()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var user = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        var admin = await Admin();

        var workspaces = await Read<IdOnly[]>(await Client(admin).GetAsync($"api/user/{user.Id}/workspaces", Ct));

        Assert.Equal([workspace.Id], workspaces.Select(w => w.Id));
    }

    /// <summary>The near miss works on a workspace of its own, so it holds the membership the listing reads.</summary>
    [Fact]
    public async Task LoadUserWorkspaces_is_forbidden_for_another_user()
    {
        var workspace = TestData.Workspace();
        var own = TestData.Workspace();
        await Seed(workspace, own);
        var user = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        var other = await Actor().WithRole(UserRole.Creator).WorkerOn(own.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(other).GetAsync($"api/user/{user.Id}/workspaces", Ct));
    }

    [Fact]
    public async Task LoadUserGamespaces_is_allowed_for_the_user_it_names()
    {
        var workspace = TestData.Workspace();
        var gamespace = TestData.Gamespace(workspace, TestData.NewId());
        await Seed(workspace, gamespace);
        var user = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var gamespaces = await Read<IdOnly[]>(await Client(user).GetAsync($"api/user/{user.Id}/gamespaces", Ct));

        Assert.Equal([gamespace.Id], gamespaces.Select(g => g.Id));
    }

    [Fact]
    public async Task LoadUserGamespaces_is_forbidden_for_another_user()
    {
        var workspace = TestData.Workspace();
        var gamespace = TestData.Gamespace(workspace, TestData.NewId());
        await Seed(workspace, gamespace);
        var user = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        var other = await Actor().WithRole(UserRole.Creator).PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        await AssertForbidden(() => Client(other).GetAsync($"api/user/{user.Id}/gamespaces", Ct));
    }

    [Fact]
    public async Task AddOrUpdateUser_is_allowed_for_an_administrator()
    {
        var admin = await Admin();
        var user = await Actor().SeedAsync(Ct);

        var response = await Client(admin).PostAsync("api/user", Body(new ChangedUser { Id = user.Id, Name = user.Name, WorkspaceLimit = 4 }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(4, await ReadBack(db => db.Users.Where(u => u.Id == user.Id).Select(u => u.WorkspaceLimit).SingleAsync(Ct)));
    }

    [Fact]
    public async Task AddOrUpdateUser_is_forbidden_for_a_creator()
    {
        var creator = await Creator();
        var user = await Actor().SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).PostAsync(
            "api/user", Body(new ChangedUser { Id = user.Id, Name = user.Name, Role = UserRole.Administrator }), Ct));
    }

    /// <summary>Any user may delete their own user row.</summary>
    [Fact]
    public async Task DeleteUser_is_allowed_for_the_user_it_names()
    {
        var user = await Actor().SeedAsync(Ct);

        var response = await Client(user).DeleteAsync($"api/user/{user.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.False(await ReadBack(db => db.Users.AnyAsync(u => u.Id == user.Id, Ct)));
    }

    [Fact]
    public async Task DeleteUser_is_allowed_for_an_administrator_on_another_user()
    {
        var admin = await Admin();
        var user = await Actor().SeedAsync(Ct);

        var response = await Client(admin).DeleteAsync($"api/user/{user.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.False(await ReadBack(db => db.Users.AnyAsync(u => u.Id == user.Id, Ct)));
    }

    [Fact]
    public async Task DeleteUser_is_forbidden_for_a_creator_on_another_user()
    {
        var creator = await Creator();
        var user = await Actor().SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).DeleteAsync($"api/user/{user.Id}", Ct));
    }

    [Fact]
    public async Task GetUserKeys_is_allowed_for_an_administrator()
    {
        var owner = await Actor().SeedAsync(Ct);
        await UserApiKey(owner);
        var admin = await Admin();

        var keys = await Read<ApiKey[]>(await Client(admin).GetAsync($"api/user/{owner.Id}/keys", Ct));

        Assert.Single(keys);
    }

    [Fact]
    public async Task GetUserKeys_is_forbidden_for_a_creator()
    {
        var owner = await Actor().SeedAsync(Ct);
        var creator = await Creator();

        await AssertForbidden(() => Client(creator).GetAsync($"api/user/{owner.Id}/keys", Ct));
    }

    [Fact]
    public async Task CreateUserKey_is_allowed_for_an_administrator()
    {
        var admin = await Admin();
        var owner = await Actor().SeedAsync(Ct);

        var response = await Client(admin).PostAsync($"api/apikey/{owner.Id}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(1, await ReadBack(db => db.ApiKeys.CountAsync(k => k.UserId == owner.Id, Ct)));
    }

    /// <summary>A creator may not mint a key for itself either.</summary>
    [Fact]
    public async Task CreateUserKey_is_forbidden_for_a_creator()
    {
        var creator = await Creator();

        await AssertForbidden(() => Client(creator).PostAsync($"api/apikey/{creator.Id}", null, Ct));
    }

    [Fact]
    public async Task DeleteUserKey_is_allowed_for_an_administrator()
    {
        var owner = await Actor().SeedAsync(Ct);
        await UserApiKey(owner);
        string keyId = await ReadBack(db => db.ApiKeys.Where(k => k.UserId == owner.Id).Select(k => k.Id).SingleAsync(Ct));
        var admin = await Admin();

        var response = await Client(admin).DeleteAsync($"api/apikey/{keyId}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.False(await ReadBack(db => db.ApiKeys.AnyAsync(k => k.Id == keyId, Ct)));
    }

    /// <summary>The creator owns the key it tries to delete.</summary>
    [Fact]
    public async Task DeleteUserKey_is_forbidden_for_a_creator_on_its_own_key()
    {
        var creator = await Creator();
        await UserApiKey(creator);
        string keyId = await ReadBack(db => db.ApiKeys.Where(k => k.UserId == creator.Id).Select(k => k.Id).SingleAsync(Ct));

        await AssertForbidden(() => Client(creator).DeleteAsync($"api/apikey/{keyId}", Ct));
    }

    [Fact]
    public async Task IsWorker_is_allowed_for_any_user_about_another_user()
    {
        var caller = await Actor().SeedAsync(Ct);
        var creator = await Creator();

        var canWork = await Read<bool>(await Client(caller).GetAsync($"api/user/{creator.Id}/worker", Ct));

        Assert.True(canWork);
    }

    [Fact]
    public async Task RegisterUser_is_allowed_for_any_signed_in_caller()
    {
        var caller = await Actor().Unregistered().SeedAsync(Ct);

        var response = await Client(caller).PostAsync("api/user/register", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task RegisterUser_is_refused_without_a_credential()
    {
        await AssertRefused(HttpStatusCode.Unauthorized, null, () => Client().PostAsync("api/user/register", null, Ct));
    }

    [Fact]
    public async Task GetAppVersionInfo_is_allowed_for_any_signed_in_caller()
    {
        var caller = await Actor().SeedAsync(Ct);

        var response = await Client(caller).GetAsync("api/version", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task GetAppVersionInfo_is_refused_without_a_credential()
    {
        var response = await Client().GetAsync("api/version", Ct);

        await AssertStatus(HttpStatusCode.Unauthorized, response);
    }
}
