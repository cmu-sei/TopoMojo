// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;

namespace TopoMojo.Api
{
    /// <summary>
    /// Every authenticated identity on the request names the same subject. A request may carry several
    /// credentials (a bearer token with the console cookie, say), but they must all be the same user's.
    /// </summary>
    public class SameSubjectRequirement : IAuthorizationRequirement
    {
    }

    /// <summary>
    /// Marks an action that issues the console cookie. There the cookie identity yields to any other
    /// credential on the request, so signing in as another user replaces an existing cookie.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public class ReplacesCookieIdentityAttribute : Attribute
    {
        /// <summary>
        /// The identities that count for an action: all authenticated ones, less the cookie identity when
        /// <paramref name="replacesCookie"/> is set and another credential is present.
        /// </summary>
        public static ClaimsIdentity[] EffectiveIdentities(ClaimsPrincipal principal, bool replacesCookie)
        {
            var identities = principal.Identities.Where(i => i.IsAuthenticated).ToArray();

            if (!replacesCookie)
                return identities;

            var others = identities.Where(i => i.AuthenticationType != AppConstants.CookieScheme).ToArray();

            return others.Length > 0 ? others : identities;
        }
    }

    public class SameSubjectHandler : AuthorizationHandler<SameSubjectRequirement>
    {
        protected override Task HandleRequirementAsync(
            AuthorizationHandlerContext context,
            SameSubjectRequirement requirement
        )
        {
            bool replacesCookie = context.Resource is HttpContext http
                && http.GetEndpoint()?.Metadata.GetMetadata<ReplacesCookieIdentityAttribute>() is not null;

            int subjects = ReplacesCookieIdentityAttribute
                .EffectiveIdentities(context.User, replacesCookie)
                .Select(SubjectOf)
                .Distinct(StringComparer.Ordinal)
                .Count();

            if (subjects <= 1)
                context.Succeed(requirement);

            return Task.CompletedTask;
        }

        private static string SubjectOf(ClaimsIdentity identity) =>
            identity.FindFirst(AppConstants.SubjectClaimName)?.Value ??
            identity.FindFirst(AppConstants.ClientIdClaimName)?.Value ??
            "";
    }
}
