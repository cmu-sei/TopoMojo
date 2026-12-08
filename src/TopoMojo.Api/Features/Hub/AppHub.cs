// Copyright 2025 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using TopoMojo.Api.Data.Abstractions;
using TopoMojo.Api.Exceptions;
using TopoMojo.Api.Models;

namespace TopoMojo.Api.Hubs
{
    public interface IHubEvent
    {
        Task GlobalEvent(BroadcastEvent<string> broadcastEvent);
        Task TopoEvent(BroadcastEvent<Workspace> broadcastEvent);
        Task TemplateEvent(BroadcastEvent<Template> broadcastEvent);
        Task DocumentEvent(BroadcastEvent<object> broadcastEvent);
        Task DocumentEvent(BroadcastEvent<Document> broadcastEvent);
        Task VmEvent(BroadcastEvent<VmState> broadcastEvent);
        Task PresenceEvent(BroadcastEvent broadcastEvent);
        Task GameEvent(BroadcastEvent<GameState> broadcastEvent);
        Task DispatchEvent(BroadcastEvent<Dispatch> broadcastEvent);
    }

    public interface IHubAction
    {
        Task Listen(string id);
        Task Leave(string id);
        Task Greet(string id);
        // Task Typing(string id, bool value);
        Task TemplateMessage(string action, Template model);
        Task Edited(string id, object edits);
        Task CursorChanged(string id, object positions);
    }

    /// <remarks>
    /// A connection is in at most one channel: the one it last joined with Listen.
    /// Every client-sent broadcast goes only to that channel, and only while the
    /// caller still passes the Listen check, so a connection can't publish into a
    /// channel it never joined or keep publishing after its access is removed.
    /// Removing a worker or player also takes their connections out of the
    /// channel (see <see cref="HubChannels"/>), so they stop receiving it too.
    /// </remarks>
    [Authorize(AppConstants.TicketOnlyPolicy)]
    public class AppHub(
        ILogger<AppHub> logger,
        IUserStore userStore,
        HubCache cache
        ) : Hub<IHubEvent>, IHubAction
    {
        private readonly ILogger<AppHub> _logger = logger;
        private readonly HubCache _cache = cache;
        private readonly IUserStore _store = userStore;

        // HubCache is the record of which channel each connection is in, so that
        // HubChannels.Evict can take a connection out from outside the hub.
        private string JoinedChannel => _cache.Connections.TryGetValue(Context.ConnectionId, out var connection)
            ? connection.Room
            : null;

        public async override Task OnConnectedAsync()
        {
            await base.OnConnectedAsync();

            _logger.LogDebug("connected {name} {uid} {cid}",
                Context.User.FindFirstValue("name"),
                Context.UserIdentifier,
                Context.ConnectionId
            );
        }

        public override async Task OnDisconnectedAsync(Exception ex)
        {
            await base.OnDisconnectedAsync(ex);

            string channelId = JoinedChannel;

            if (!string.IsNullOrEmpty(channelId))
                await Leave(channelId);
        }

        public async Task Listen(string channelId)
        {
            if (!await CanJoin(channelId))
                throw new ActionForbidden();

            string current = JoinedChannel;
            if (!string.IsNullOrEmpty(current) && current != channelId)
                await Leave(current);

            var actor = Context.User.ToModel();

            var entry = new CachedConnection
            {
                Id = Context.ConnectionId,
                ProfileId = actor.Id,
                ProfileName = actor.Name,
                Room = channelId
            };

            // Record the connection before joining the group, then check access again.
            // Access removed while this ran is either seen by the second check, or was
            // removed after the record was visible to HubChannels.Evict, which evicts it.
            // If either step fails or throws, the connection is taken back out.
            bool allowed = false;
            try
            {
                _cache.Connections[Context.ConnectionId] = entry;
                await Groups.AddToGroupAsync(Context.ConnectionId, channelId);
                allowed = await CanJoin(channelId);
            }
            finally
            {
                if (!allowed)
                {
                    _cache.Connections.TryRemove(KeyValuePair.Create(Context.ConnectionId, entry));
                    await Groups.RemoveFromGroupAsync(Context.ConnectionId, channelId);
                }
            }

            if (!allowed)
                throw new ActionForbidden();

            await Clients.OthersInGroup(channelId).PresenceEvent(new BroadcastEvent(Context.User, "PRESENCE.ARRIVED"));
        }

        public async Task Leave(string channelId)
        {
            // Only the joined channel can be left; anything else is a no-op, so
            // a client can't announce a departure in a channel it isn't in.
            if (string.IsNullOrEmpty(channelId) || channelId != JoinedChannel)
                return;

            _logger.LogDebug("leave {channelId} {name} {cid}",
                channelId,
                Context.User?.Identity.Name,
                Context.ConnectionId
            );

            _cache.Connections.TryRemove(Context.ConnectionId, out CachedConnection _);

            await Groups.RemoveFromGroupAsync(Context.ConnectionId, channelId);

            await Clients.OthersInGroup(channelId).PresenceEvent(new BroadcastEvent(Context.User, "PRESENCE.DEPARTED"));
        }

        public async Task Greet(string channelId)
        {
            string channel = await AuthorizeBroadcast(channelId);
            await Clients.OthersInGroup(channel).PresenceEvent(new BroadcastEvent(Context.User, "PRESENCE.GREETED"));
        }

        // public Task Typing(string channelId, bool val)
        // {
        //     return Clients.OthersInGroup(channelId).ChatEvent(new BroadcastEvent<Message>(Context.User, (val) ? "CHAT.TYPING" : "CHAT.IDLE", null));
        // }

        public async Task TemplateMessage(string action, Template model)
        {
            string channel = await AuthorizeBroadcast(model?.WorkspaceId);
            await Clients.OthersInGroup(channel).TemplateEvent(new BroadcastEvent<Template>(Context.User, action, model));
        }

        public async Task Edited(string channelId, object edits)
        {
            string channel = await AuthorizeBroadcast(channelId);
            await Clients.OthersInGroup(channel).DocumentEvent(new BroadcastEvent<object>(Context.User, "DOCUMENT.UPDATED", edits));
        }

        public async Task CursorChanged(string channelId, object positions)
        {
            string channel = await AuthorizeBroadcast(channelId);
            await Clients.OthersInGroup(channel).DocumentEvent(new BroadcastEvent<object>(Context.User, "DOCUMENT.CURSOR", positions));
        }

        /// <summary>
        /// Returns the joined channel if the caller named it and may still use it.
        /// A connection that has lost access is removed from the channel.
        /// </summary>
        private async Task<string> AuthorizeBroadcast(string channelId)
        {
            string joined = JoinedChannel;

            if (string.IsNullOrEmpty(joined) || joined != channelId)
                throw new ActionForbidden();

            if (!await CanJoin(joined))
            {
                await Leave(joined);
                throw new ActionForbidden();
            }

            return joined;
        }

        private async Task<bool> CanJoin(string channelId)
        {
            if (string.IsNullOrEmpty(channelId))
                return false;

            // a gamespace apikey yields a user.id == gamespace.id
            return
                Context.User.ToModel().IsAdmin ||
                Context.UserIdentifier == channelId ||
                await _store.CanInteract(Context.UserIdentifier, channelId);
        }

    }
}
