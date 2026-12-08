// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using TopoMojo.Api.Data.Abstractions;
using TopoMojo.Api.Models;
using TopoMojo.Api.Services;

namespace TopoMojo.Api.Hubs;

/// <summary>
/// Server-side changes to who is in a hub channel.
/// </summary>
public class HubChannels(
    IHubContext<AppHub, IHubEvent> hub,
    HubCache cache,
    IUserStore userStore
)
{
    /// <summary>
    /// Takes a subject's connections out of a channel once their access to it has
    /// been removed, so they stop receiving its events, and tells the rest of the
    /// channel they left. Admins keep their connections, since they can join any channel.
    /// </summary>
    public async Task Evict(string subjectId, string channelId)
    {
        var connections = cache.Connections.Values
            .Where(c => c.ProfileId == subjectId && c.Room == channelId)
            .ToArray();

        if (connections.Length == 0)
            return;

        var user = await userStore.Retrieve(subjectId);
        if (user is not null && UserService.ResolveEffectiveRole(user.Role, user.LastIdpAssignedRole) == UserRole.Administrator)
            return;

        foreach (var connection in connections)
        {
            cache.Connections.TryRemove(connection.Id, out _);
            await hub.Groups.RemoveFromGroupAsync(connection.Id, channelId);
        }

        var subject = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(AppConstants.SubjectClaimName, subjectId),
            new Claim(AppConstants.NameClaimName, connections[0].ProfileName ?? string.Empty),
        ]));

        await hub.Clients.Group(channelId).PresenceEvent(new BroadcastEvent(subject, "PRESENCE.DEPARTED"));
    }
}
