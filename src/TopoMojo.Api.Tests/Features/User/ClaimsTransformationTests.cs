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
/// <c>UserClaimsTransformation</c>: how a caller's role, identity and disabled state are resolved from the
/// user row, the identity provider's roles claim and the service account claim, and how long the result is
/// cached, under the shipped options (roles at <c>realm_access.roles</c>, the default role map, service
/// accounts on <c>client_id</c>).
/// </summary>
public class ClaimsTransformationTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private Task<UserRole?> StoredIdpRole(string id) =>
        ReadBack(db => db.Users.Where(u => u.Id == id).Select(u => u.LastIdpAssignedRole).SingleAsync(Ct));

    [Fact]
    public async Task An_idp_administrator_role_admits_an_app_user_to_an_admin_route()
    {
        var user = await Actor().SeedAsync(Ct);

        var response = await UserClientWithIdpRoles(user, "administrator").GetAsync("api/users", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task An_idp_creator_role_is_refused_an_admin_route()
    {
        var user = await Actor().SeedAsync(Ct);

        var response = await UserClientWithIdpRoles(user, "creator").GetAsync("api/users", Ct);

        await AssertStatus(HttpStatusCode.Forbidden, response);
    }

    [Fact]
    public async Task The_strongest_idp_role_is_stored_as_the_last_idp_assigned_role()
    {
        var user = await Actor().SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await UserClientWithIdpRoles(user, "builder", "observer", "user").GetAsync("api/user", Ct));

        Assert.Equal(UserRole.Observer, await StoredIdpRole(user.Id));
    }

    [Fact]
    public async Task A_weaker_idp_role_leaves_the_app_role_in_force()
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        var me = await Read<UserModel>(await UserClientWithIdpRoles(creator, "builder").GetAsync("api/user", Ct));

        Assert.Equal(UserRole.Creator, me.Role);
    }

    [Fact]
    public async Task An_unmapped_idp_role_is_ignored()
    {
        var user = await Actor().SeedAsync(Ct);

        var me = await Read<UserModel>(await UserClientWithIdpRoles(user, "superuser").GetAsync("api/user", Ct));

        Assert.Equal(UserRole.User, me.Role);
        Assert.Null(await StoredIdpRole(user.Id));
    }

    [Fact]
    public async Task A_token_without_the_roles_claim_clears_the_last_idp_assigned_role()
    {
        var user = await Actor().WithIdpRole(UserRole.Creator).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(user).GetAsync("api/user", Ct));

        Assert.Null(await StoredIdpRole(user.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_administrator_role_the_identity_provider_took_away_is_gone_on_the_next_sign_in(bool otherRoles)
    {
        var user = await Actor().WithIdpRole(UserRole.Administrator).SeedAsync(Ct);
        var client = otherRoles ? UserClientWithIdpRoles(user, "user") : Client(user);

        await AssertStatus(HttpStatusCode.Forbidden, await client.GetAsync("api/users", Ct));
    }

    /// <summary>A caller with no user row still takes the identity provider's role.</summary>
    [Fact]
    public async Task An_unregistered_caller_with_the_idp_administrator_role_is_an_administrator()
    {
        var stranger = await Actor().Unregistered().SeedAsync(Ct);

        var response = await UserClientWithIdpRoles(stranger, "administrator").GetAsync("api/users", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task A_disabled_user_is_refused_with_user_disabled()
    {
        var disabled = await Actor().WithRole(UserRole.Disabled).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.BadRequest, "UserDisabled", () => Client(disabled).GetAsync("api/user", Ct));
    }

    [Theory]
    [InlineData("user")]
    [InlineData("creator")]
    [InlineData("administrator")]
    public async Task A_disabled_user_is_refused_whatever_idp_role_it_holds(string idpRole)
    {
        var disabled = await Actor().WithRole(UserRole.Disabled).SeedAsync(Ct);

        await AssertRefused(
            HttpStatusCode.BadRequest,
            "UserDisabled",
            () => UserClientWithIdpRoles(disabled, idpRole).GetAsync("api/user", Ct));
    }

    [Fact]
    public async Task A_user_who_is_not_disabled_still_gets_its_strongest_role()
    {
        var builder = await Actor().WithRole(UserRole.Builder).SeedAsync(Ct);

        var me = await Read<UserModel>(await UserClientWithIdpRoles(builder, "user", "creator").GetAsync("api/user", Ct));

        Assert.Equal(UserRole.Creator, me.Role);
    }

    [Fact]
    public async Task An_unknown_service_account_client_id_is_refused_even_with_a_registered_subject()
    {
        var user = await Actor().SeedAsync(Ct);
        var client = UserClientWithIdpRoles(user);
        client.DefaultRequestHeaders.Add(TestAuthHandler.ClaimHeader, $"client_id=unknown-{TestData.Short()}");

        await AssertRefused(HttpStatusCode.BadRequest, "UserServiceAccountResolutionFailed", () => client.GetAsync("api/user", Ct));
    }

    /// <summary>The service account claim wins over the subject: the caller is the service account's user.</summary>
    [Fact]
    public async Task A_service_account_claim_takes_precedence_over_the_subject()
    {
        string clientId = $"svc-{TestData.Short()}";
        var account = await Actor().AsServiceAccount(clientId).SeedAsync(Ct);
        var user = await Actor().SeedAsync(Ct);
        var client = UserClientWithIdpRoles(user);
        client.DefaultRequestHeaders.Add(TestAuthHandler.ClaimHeader, $"client_id={clientId}");

        var me = await Read<UserModel>(await client.GetAsync("api/user", Ct));

        Assert.Equal(account.Id, me.Id);
    }

    [Fact]
    public async Task A_disabled_service_account_is_refused_with_user_disabled()
    {
        string clientId = $"svc-{TestData.Short()}";
        await Actor().WithRole(UserRole.Disabled).AsServiceAccount(clientId).SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.BadRequest, "UserDisabled", () => TokenClient($"client_id={clientId}").GetAsync("api/user", Ct));
    }

    [Fact]
    public async Task A_disabled_service_account_is_refused_whatever_its_token_says()
    {
        string clientId = $"svc-{TestData.Short()}";
        await Actor().WithRole(UserRole.Disabled).WithIdpRole(UserRole.Administrator).AsServiceAccount(clientId).SeedAsync(Ct);
        var client = TokenClient($"client_id={clientId}");
        client.DefaultRequestHeaders.Add(TestAuthHandler.JsonClaimHeader, "realm_access={\"roles\":[\"administrator\"]}");

        await AssertRefused(HttpStatusCode.BadRequest, "UserDisabled", () => client.GetAsync("api/user", Ct));
    }

    /// <summary>An administrator's change to a user reaches the user's next request: the cached claims are dropped.</summary>
    [Fact]
    public async Task Disabling_a_signed_in_user_takes_effect_on_the_next_request()
    {
        var user = await Actor().SeedAsync(Ct);
        await AssertStatus(HttpStatusCode.OK, await Client(user).GetAsync("api/user", Ct));
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(admin).PostAsync("api/user", Body(new ChangedUser { Id = user.Id, Name = user.Name, Role = UserRole.Disabled }), Ct));

        await AssertError(HttpStatusCode.BadRequest, "UserDisabled", await Client(user).GetAsync("api/user", Ct));
    }

    /// <summary>
    /// A service account's claims are cached under its client id, while an update drops the cache entry under
    /// the user id, so a service account keeps its old role for up to two minutes after it is changed.
    /// </summary>
    [Fact]
    public async Task Disabling_a_signed_in_service_account_leaves_its_cached_role_in_force()
    {
        string clientId = $"svc-{TestData.Short()}";
        var account = await Actor().WithRole(UserRole.Creator).AsServiceAccount(clientId).SeedAsync(Ct);
        var service = TokenClient($"client_id={clientId}");
        await AssertStatus(HttpStatusCode.OK, await service.GetAsync("api/user", Ct));
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(admin).PostAsync("api/user", Body(new ChangedUser
        {
            Id = account.Id,
            Name = account.Name,
            ServiceAccountClientId = clientId,
            Role = UserRole.Disabled
        }), Ct));
        Assert.Equal(UserRole.Disabled, (await ReadBack(db => db.Users.FindAsync([account.Id], Ct).AsTask())).Role);

        var me = await Read<UserModel>(await service.GetAsync("api/user", Ct));
        Assert.Equal(UserRole.Creator, me.Role);
    }

    /// <summary>Deleting a user leaves its cached claims, so a signed-in administrator keeps the role for up to two minutes.</summary>
    [Fact]
    public async Task A_deleted_administrator_keeps_its_cached_role()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        await AssertStatus(HttpStatusCode.OK, await Client(admin).GetAsync("api/users", Ct));

        await AssertStatus(HttpStatusCode.OK, await Client(admin).DeleteAsync($"api/user/{admin.Id}", Ct));
        Assert.Null(await ReadBack(db => db.Users.FindAsync([admin.Id], Ct).AsTask()));

        await AssertStatus(HttpStatusCode.OK, await Client(admin).GetAsync("api/users", Ct));
    }
}

/// <summary>The service account claim type changed to <c>azp</c>.</summary>
public class AzpServiceAccountTests(DatabaseFixture fixture, AzpServiceAccountFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AzpServiceAccountFactory>
{
    [Fact]
    public async Task A_service_account_is_resolved_by_the_configured_claim()
    {
        string clientId = $"svc-{TestData.Short()}";
        var account = await Actor().AsServiceAccount(clientId).SeedAsync(Ct);

        var me = await Read<UserModel>(await TokenClient($"{AzpServiceAccountFactory.ClaimType}={clientId}").GetAsync("api/user", Ct));

        Assert.Equal(account.Id, me.Id);
    }

    [Fact]
    public async Task A_client_id_claim_is_ignored()
    {
        var user = await Actor().SeedAsync(Ct);
        var client = UserClientWithIdpRoles(user);
        client.DefaultRequestHeaders.Add(TestAuthHandler.ClaimHeader, $"client_id=unknown-{TestData.Short()}");

        var me = await Read<UserModel>(await client.GetAsync("api/user", Ct));

        Assert.Equal(user.Id, me.Id);
    }
}

/// <summary>Service account sign-in turned off with the claim type "null".</summary>
public class NoServiceAccountsTests(DatabaseFixture fixture, NoServiceAccountsFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<NoServiceAccountsFactory>
{
    [Fact]
    public async Task A_matching_client_id_is_ignored_when_the_token_has_a_subject()
    {
        string clientId = $"svc-{TestData.Short()}";
        await Actor().WithRole(UserRole.Administrator).AsServiceAccount(clientId).SeedAsync(Ct);
        var user = await Actor().SeedAsync(Ct);
        var client = UserClientWithIdpRoles(user);
        client.DefaultRequestHeaders.Add(TestAuthHandler.ClaimHeader, $"client_id={clientId}");

        var me = await Read<UserModel>(await client.GetAsync("api/user", Ct));

        Assert.Equal((user.Id, UserRole.User), (me.Id, me.Role));
    }

    /// <summary>A client-credentials token, with no subject, is taken as an unregistered user whose id is the client id.</summary>
    [Fact]
    public async Task A_token_with_only_a_client_id_signs_in_as_an_unregistered_user_named_by_it()
    {
        string clientId = $"svc-{TestData.Short()}";
        await Actor().WithRole(UserRole.Administrator).AsServiceAccount(clientId).SeedAsync(Ct);

        var me = await Read<UserModel>(await TokenClient($"client_id={clientId}").GetAsync("api/user", Ct));

        Assert.Equal((clientId, UserRole.User), (me.Id, me.Role));
    }
}

/// <summary>Identity-provider roles turned off with the claims path "null".</summary>
public class NoIdpRolesTests(DatabaseFixture fixture, NoIdpRolesFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<NoIdpRolesFactory>
{
    [Fact]
    public async Task An_idp_administrator_role_is_refused_an_admin_route()
    {
        var user = await Actor().SeedAsync(Ct);

        var response = await UserClientWithIdpRoles(user, "administrator").GetAsync("api/users", Ct);

        await AssertStatus(HttpStatusCode.Forbidden, response);
    }

    [Fact]
    public async Task The_last_idp_assigned_role_is_cleared()
    {
        var user = await Actor().WithIdpRole(UserRole.Administrator).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await UserClientWithIdpRoles(user, "administrator").GetAsync("api/user", Ct));

        Assert.Null(await ReadBack(db => db.Users.Where(u => u.Id == user.Id).Select(u => u.LastIdpAssignedRole).SingleAsync(Ct)));
    }
}

/// <summary>A role name added to <c>Oidc:UserRolesClaimMap</c>.</summary>
public class CustomIdpRoleMapTests(DatabaseFixture fixture, CustomIdpRoleMapFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<CustomIdpRoleMapFactory>
{
    [Fact]
    public async Task A_configured_role_name_maps_to_its_role()
    {
        var user = await Actor().SeedAsync(Ct);

        var response = await UserClientWithIdpRoles(user, CustomIdpRoleMapFactory.AdminRole).GetAsync("api/users", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    /// <summary>Configuration binding adds to the default map rather than replacing it.</summary>
    [Fact]
    public async Task The_default_role_names_still_map()
    {
        var user = await Actor().SeedAsync(Ct);

        var response = await UserClientWithIdpRoles(user, "administrator").GetAsync("api/users", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }
}

/// <summary>A role map entry to Disabled in <c>Oidc:UserRolesClaimMap</c>.</summary>
public class DisabledIdpRoleMapTests(DatabaseFixture fixture, DisabledIdpRoleMapFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<DisabledIdpRoleMapFactory>
{
    [Fact]
    public async Task A_map_entry_to_disabled_does_not_disable_a_user()
    {
        var user = await Actor().SeedAsync(Ct);

        var me = await Read<UserModel>(await UserClientWithIdpRoles(user, DisabledIdpRoleMapFactory.DisabledRole).GetAsync("api/user", Ct));

        Assert.Equal((user.Id, UserRole.User), (me.Id, me.Role));
    }
}
