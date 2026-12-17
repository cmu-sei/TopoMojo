// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Collections.Generic;
using TopoMojo.Api.Tests.Support;

namespace TopoMojo.Api.Tests.Features.Users;

/// <summary>Service accounts are matched on the <c>azp</c> claim instead of <c>client_id</c>.</summary>
public class AzpServiceAccountFactory : TopoMojoAppFactory
{
    public const string ClaimType = "azp";

    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new("Oidc:ServiceAccountClientIdClaimType", ClaimType)];
}

/// <summary>Service account sign-in turned off, the documented way: the claim type is the string "null".</summary>
public class NoServiceAccountsFactory : TopoMojoAppFactory
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new("Oidc:ServiceAccountClientIdClaimType", "null")];
}

/// <summary>Identity-provider roles turned off: the roles claim path is the string "null".</summary>
public class NoIdpRolesFactory : TopoMojoAppFactory
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new("Oidc:UserRolesClaimPath", "null")];
}

/// <summary>One more identity-provider role name mapped, <c>topomojo-admins</c> to Administrator.</summary>
public class CustomIdpRoleMapFactory : TopoMojoAppFactory
{
    public const string AdminRole = "topomojo-admins";

    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new($"Oidc:UserRolesClaimMap:{AdminRole}", "Administrator")];
}

public class DisabledIdpRoleMapFactory : TopoMojoAppFactory
{
    public const string DisabledRole = "topomojo-disabled";

    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new($"Oidc:UserRolesClaimMap:{DisabledRole}", "Disabled")];
}
