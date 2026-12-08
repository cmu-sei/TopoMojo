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
    /// channel they left. A subject who can still join the channel another way
    /// (an admin, or a gamespace's manager) keeps their connections.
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

        if (await userStore.CanInteract(subjectId, channelId))
            return;

        int removed = 0;
        foreach (var connection in connections)
        {
            // Only remove the entry seen above: if the connection has since moved to
            // another channel, its new entry stays.
            if (!cache.Connections.TryRemove(KeyValuePair.Create(connection.Id, connection)))
                continue;

            await hub.Groups.RemoveFromGroupAsync(connection.Id, channelId);
            removed++;
        }

        if (removed == 0)
            return;

        var subject = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(AppConstants.SubjectClaimName, subjectId),
            new Claim(AppConstants.NameClaimName, connections[0].ProfileName ?? string.Empty),
        ]));

        await hub.Clients.Group(channelId).PresenceEvent(new BroadcastEvent(subject, "PRESENCE.DEPARTED"));
    }
}
