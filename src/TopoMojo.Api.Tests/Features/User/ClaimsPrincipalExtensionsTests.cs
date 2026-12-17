// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Security.Claims;
using TopoMojo.Api.Models;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Users;

/// <summary>How <c>ClaimsPrincipalExtensions.ToModel</c> reads the caller's role.</summary>
public sealed class ClaimsPrincipalExtensionsTests
{
    [Theory]
    [InlineData("Builder", UserRole.Builder)]
    [InlineData("Administrator", UserRole.Administrator)]
    [InlineData("Builder, Creator", UserRole.User)]
    [InlineData("Builder,Creator", UserRole.User)]
    [InlineData("Superuser", UserRole.User)]
    [InlineData("99", UserRole.User)]
    [InlineData("", UserRole.User)]
    public void ToModel_reads_a_single_role_name(string role, UserRole expected)
    {
        var principal = new ClaimsPrincipal(Identity("user-1", role));

        Assert.Equal(expected, principal.ToModel().Role);
    }

    [Fact]
    public void ToModel_reads_no_role_claim_as_user()
    {
        var principal = new ClaimsPrincipal(Identity("user-1", null));

        Assert.Equal(UserRole.User, principal.ToModel().Role);
    }

    /// <summary>The role comes from the identity that gives the subject, not from every identity's roles.</summary>
    [Fact]
    public void ToModel_takes_the_role_of_the_subjects_identity()
    {
        var principal = new ClaimsPrincipal([
            Identity("user-1", nameof(UserRole.Builder)),
            Identity("user-1", nameof(UserRole.Creator)),
        ]);

        var user = principal.ToModel();

        Assert.Equal(("user-1", UserRole.Builder), (user.Id, user.Role));
    }

    [Fact]
    public void ToModel_takes_the_first_role_claim_of_an_identity()
    {
        var identity = Identity("user-1", nameof(UserRole.Builder));
        identity.AddClaim(new Claim(AppConstants.RoleClaimName, nameof(UserRole.Creator)));

        Assert.Equal(UserRole.Builder, new ClaimsPrincipal(identity).ToModel().Role);
    }

    private static ClaimsIdentity Identity(string subject, string role)
    {
        var identity = new ClaimsIdentity("Test");
        identity.AddClaim(new Claim(AppConstants.SubjectClaimName, subject));

        if (role is not null)
            identity.AddClaim(new Claim(AppConstants.RoleClaimName, role));

        return identity;
    }
}
