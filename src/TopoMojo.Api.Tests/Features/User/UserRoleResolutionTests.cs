// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using TopoMojo.Api.Models;
using TopoMojo.Api.Services;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Users;

/// <summary>How a user's app role and last identity-provider role combine.</summary>
public sealed class UserRoleResolutionTests
{
    [Theory]
    [InlineData(UserRole.Administrator)]
    [InlineData(UserRole.Creator)]
    [InlineData(UserRole.User)]
    public void A_disabled_app_role_wins_over_any_idp_role(UserRole idpRole)
    {
        Assert.Equal(UserRole.Disabled, UserService.ResolveEffectiveRole(UserRole.Disabled, idpRole));
    }

    [Fact]
    public void A_disabled_user_with_the_idp_administrator_role_is_not_an_administrator()
    {
        var user = new User { Role = UserRole.Disabled, LastIdpAssignedRole = UserRole.Administrator };

        Assert.Equal((false, false, false, false), (user.IsAdmin, user.IsCreator, user.IsObserver, user.IsBuilder));
    }

    [Fact]
    public void The_stronger_of_the_app_and_idp_roles_applies_otherwise()
    {
        Assert.Equal(UserRole.Creator, UserService.ResolveEffectiveRole(UserRole.Builder, UserRole.Creator));
    }
}
