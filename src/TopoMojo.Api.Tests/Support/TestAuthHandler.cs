// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Crucible.Api.Testing;

/// <summary>
/// Stands in for JWT bearer token validation, minting the identity a validated token would have produced.
/// </summary>
/// <remarks>
/// <para>
/// The Crucible test standard's <c>TestAuthHandler</c>, adapted: the factory installs it as the handler of
/// the application's own <c>Bearer</c> scheme rather than under a scheme of its own, because every
/// TopoMojo policy names its schemes, and the API key, ticket and cookie schemes stay real beside it.
/// </para>
/// <para>
/// Everything downstream is real: <c>UserClaimsTransformation</c> loads the user from the database and
/// replaces these claims with the user's id, name, scope, limits and role, so what a caller may do is
/// decided by the rows a test seeds.
/// </para>
/// <para>
/// A token carries a <c>sub</c> (<see cref="UserHeader"/>), optionally a <c>name</c>
/// (<see cref="NameHeader"/>), and any other claim an identity provider issues and the application reads
/// (<see cref="ClaimHeader"/>): a <c>client_id</c> for a service account, or the IdP roles claim. A request
/// with neither a user nor a claim header carries no token.
/// </para>
/// </remarks>
internal sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <summary>The user id, which becomes the <c>sub</c> claim.</summary>
    public const string UserHeader = "X-Test-User";

    /// <summary>The <c>name</c> claim.</summary>
    public const string NameHeader = "X-Test-Name";

    /// <summary>
    /// Any other token claim, as <c>type=value</c>; repeat the header for several claims.
    /// </summary>
    public const string ClaimHeader = "X-Test-Claim";

    /// <summary>
    /// A token claim whose value is JSON, as <c>type=json</c>, the way the JWT handler reads a nested
    /// claim such as Keycloak's <c>realm_access</c>.
    /// </summary>
    public const string JsonClaimHeader = "X-Test-Json-Claim";

    /// <summary>The value type the JWT handler gives a JSON claim (<c>JsonClaimValueTypes.Json</c>).</summary>
    private const string JsonValueType = "JSON";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        bool hasUser = Request.Headers.TryGetValue(UserHeader, out var user);
        bool hasClaims = Request.Headers.TryGetValue(ClaimHeader, out var extra);
        bool hasJson = Request.Headers.TryGetValue(JsonClaimHeader, out var json);

        if (!hasUser && !hasClaims && !hasJson)
        {
            // NoResult rather than Fail, so the pipeline challenges and the response is a 401.
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        List<Claim> claims = [];

        if (hasUser)
        {
            claims.Add(new Claim("sub", user.ToString()));
        }

        if (Request.Headers.TryGetValue(NameHeader, out var name))
        {
            claims.Add(new Claim("name", name.ToString()));
        }

        foreach (string pair in extra.Where(x => !string.IsNullOrEmpty(x)))
        {
            int split = pair.IndexOf('=');

            if (split <= 0)
            {
                return Task.FromResult(AuthenticateResult.Fail($"{ClaimHeader} is not type=value: '{pair}'."));
            }

            claims.Add(new Claim(pair[..split], pair[(split + 1)..]));
        }

        foreach (string pair in json.Where(x => !string.IsNullOrEmpty(x)))
        {
            int split = pair.IndexOf('=');

            if (split <= 0)
            {
                return Task.FromResult(AuthenticateResult.Fail($"{JsonClaimHeader} is not type=json: '{pair}'."));
            }

            claims.Add(new Claim(pair[..split], pair[(split + 1)..], JsonValueType));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));

        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}
