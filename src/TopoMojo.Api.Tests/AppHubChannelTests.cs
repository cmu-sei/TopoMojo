// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TopoMojo.Api.Data;
using TopoMojo.Api.Data.Abstractions;
using TopoMojo.Api.Hubs;
using UserRole = TopoMojo.Api.Models.UserRole;
using Xunit;

namespace TopoMojo.Api.Tests;

/// <summary>
/// Runs AppHub on a TestServer and drives it with real SignalR clients to check
/// that broadcasts only reach a channel the caller joined and may still use.
/// </summary>
public sealed class AppHubChannelTests : IAsyncLifetime
{
    private const string Ws1 = "ws1";
    private const string Ws2 = "ws2";
    private const string Gs1 = "gs1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WebApplication _app;
    private readonly List<HubClient> _clients = [];

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        string db = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<TopoMojoDbContextInMemory>(o => o.UseInMemoryDatabase(db));
        builder.Services.AddScoped<TopoMojoDbContext>(sp => sp.GetRequiredService<TopoMojoDbContextInMemory>());
        builder.Services.AddScoped<IUserStore>(sp =>
            HookedUserStore.Create(new UserStore(sp.GetRequiredService<TopoMojoDbContext>()), AfterCanInteract));
        builder.Services.AddSignalRHub();
        builder.Services
            .AddAuthentication(TestAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, null);
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(AppConstants.TicketOnlyPolicy, p => p.RequireAuthenticatedUser());

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapHub<AppHub>("/hub");
        await _app.StartAsync();

        await WithDb(async ctx =>
        {
            ctx.Workspaces.AddRange(
                new Data.Workspace { Id = Ws1, Name = Ws1 },
                new Data.Workspace { Id = Ws2, Name = Ws2 }
            );
            ctx.Workers.AddRange(
                new Worker { WorkspaceId = Ws1, SubjectId = "alice" },
                new Worker { WorkspaceId = Ws1, SubjectId = "bob" },
                new Worker { WorkspaceId = Ws1, SubjectId = "carol" },
                new Worker { WorkspaceId = Ws2, SubjectId = "bob" },
                new Worker { WorkspaceId = Ws2, SubjectId = "carol" },
                new Worker { WorkspaceId = Ws1, SubjectId = "root" }
            );
            ctx.Gamespaces.Add(new Data.Gamespace { Id = Gs1, Name = Gs1, ManagerId = "mgr" });
            ctx.Players.AddRange(
                new Player { GamespaceId = Gs1, SubjectId = "pat" },
                new Player { GamespaceId = Gs1, SubjectId = "quinn" },
                new Player { GamespaceId = Gs1, SubjectId = "mgr" }
            );
            ctx.Users.Add(new Data.User { Id = "root", Name = "root", Role = UserRole.Administrator });
            await ctx.SaveChangesAsync(Ct);
        });
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
            await client.DisposeAsync();
        if (_app is not null)
            await _app.DisposeAsync();
    }

    [Fact]
    public async Task NonMemberCannotBroadcastIntoAChannel()
    {
        var alice = await Join("alice", Ws1);
        var bob = await Join("bob", Ws1);
        var mallory = await Connect("mallory");

        await Assert.ThrowsAsync<HubException>(() => mallory.Connection.InvokeAsync("Listen", Ws1, Ct));
        await AssertEveryBroadcastRejected(mallory, Ws1);
        // Leave of a channel the caller isn't in is a silent no-op
        await mallory.Connection.InvokeAsync("Leave", Ws1, Ct);

        await Barrier(bob, alice);
        Assert.DoesNotContain(alice.Events, e => e.ActorId == "mallory");
    }

    [Fact]
    public async Task MemberBroadcastsReachOtherMembers()
    {
        var alice = await Join("alice", Ws1);
        var bob = await Join("bob", Ws1);

        await bob.Connection.InvokeAsync("Greet", Ws1, Ct);
        await bob.Connection.InvokeAsync("CursorChanged", Ws1, new[] { new { s = new { l = 1, c = 1 } } }, Ct);
        await bob.Connection.InvokeAsync("Edited", Ws1, new[] { new { t = "hello" } }, Ct);
        await bob.Connection.InvokeAsync("TemplateMessage", "TEMPLATE.ADDED", new { id = "t1", name = "tpl", workspaceId = Ws1 }, Ct);
        await bob.Connection.InvokeAsync("Leave", Ws1, Ct);

        var events = await alice.WaitFor(5, e => e.ActorId == "bob" && e.Action != "PRESENCE.ARRIVED");
        Assert.Equal(
            ["PRESENCE.GREETED", "DOCUMENT.CURSOR", "DOCUMENT.UPDATED", "TEMPLATE.ADDED", "PRESENCE.DEPARTED"],
            events.Select(e => e.Action)
        );
        Assert.Equal("hello", events[2].Model[0].GetProperty("t").GetString());
        Assert.Equal("tpl", events[3].Model.GetProperty("name").GetString());
    }

    [Fact]
    public async Task MemberCannotBroadcastToAChannelItHasNotJoined()
    {
        // bob is a worker on both workspaces but has only joined ws1
        var carol = await Join("carol", Ws2);
        var bob = await Join("bob", Ws1);

        await AssertEveryBroadcastRejected(bob, Ws2);

        await Barrier(await Join("alice-on-ws2", Ws2, admin: true), carol);
        Assert.DoesNotContain(carol.Events, e => e.ActorId == "bob");
    }

    [Fact]
    public async Task ListenOnAnotherChannelLeavesThePreviousOne()
    {
        var alice = await Join("alice", Ws1);
        var bob = await Join("bob", Ws1);

        await bob.Connection.InvokeAsync("Listen", Ws2, Ct);

        await alice.WaitFor(1, e => e.ActorId == "bob" && e.Action == "PRESENCE.DEPARTED");
        await Assert.ThrowsAsync<HubException>(() => bob.Connection.InvokeAsync("Edited", Ws1, new object[0], Ct));
    }

    [Fact]
    public async Task RemovedMemberIsDroppedFromTheChannelOnItsNextBroadcast()
    {
        // access removed without an eviction: the send-side recheck still catches it
        var alice = await Join("alice", Ws1);
        var carol = await Join("carol", Ws1);
        var bob = await Join("bob", Ws1);

        await RemoveWorker("bob", Ws1);

        await Assert.ThrowsAsync<HubException>(() => bob.Connection.InvokeAsync("Edited", Ws1, new object[0], Ct));
        await alice.WaitFor(1, e => e.ActorId == "bob" && e.Action == "PRESENCE.DEPARTED");
        Assert.DoesNotContain(alice.Events, e => e.ActorId == "bob" && e.Action == "DOCUMENT.UPDATED");

        await carol.Connection.InvokeAsync("Greet", Ws1, Ct);
        await Flush(bob);
        Assert.DoesNotContain(bob.Events, e => e.ActorId == "carol" && e.Action == "PRESENCE.GREETED");
    }

    [Fact]
    public async Task EvictedMemberStopsReceivingWithoutSendingAnything()
    {
        var alice = await Join("alice", Ws1);
        var carol = await Join("carol", Ws1);
        var bob = await Join("bob", Ws1);
        var bobOtherTab = await Join("bob", Ws1);

        await RemoveWorker("bob", Ws1);
        await Evict("bob", Ws1);

        await alice.WaitFor(1, e => e.ActorId == "bob" && e.Action == "PRESENCE.DEPARTED");

        await carol.Connection.InvokeAsync("Greet", Ws1, Ct);
        await Flush(bob);
        await Flush(bobOtherTab);
        Assert.DoesNotContain(bob.Events, e => e.ActorId == "carol" && e.Action == "PRESENCE.GREETED");
        Assert.DoesNotContain(bobOtherTab.Events, e => e.ActorId == "carol" && e.Action == "PRESENCE.GREETED");

        // an evicted connection's sends are rejected, and its later Leave doesn't announce again
        await Assert.ThrowsAsync<HubException>(() => bob.Connection.InvokeAsync("Greet", Ws1, Ct));
        await bob.Connection.InvokeAsync("Leave", Ws1, Ct);
        await Flush(alice);
        Assert.Single(alice.Events, e => e.ActorId == "bob" && e.Action == "PRESENCE.DEPARTED");
    }

    [Fact]
    public async Task EvictKeepsAnAdminInTheChannel()
    {
        var alice = await Join("alice", Ws1);
        var root = await Join("root", Ws1, admin: true);

        await RemoveWorker("root", Ws1);
        await Evict("root", Ws1);

        await Barrier(alice, root);
        await root.Connection.InvokeAsync("Greet", Ws1, Ct);
        await alice.WaitFor(1, e => e.ActorId == "root" && e.Action == "PRESENCE.GREETED");
        Assert.DoesNotContain(alice.Events, e => e.ActorId == "root" && e.Action == "PRESENCE.DEPARTED");
    }

    [Fact]
    public async Task GamespaceChannelIsLimitedToItsManagerAndPlayers()
    {
        var manager = await Join("mgr", Gs1);
        var pat = await Join("pat", Gs1);
        var quinn = await Join("quinn", Gs1);
        var mallory = await Connect("mallory");

        await Assert.ThrowsAsync<HubException>(() => mallory.Connection.InvokeAsync("Listen", Gs1, Ct));
        await AssertEveryBroadcastRejected(mallory, Gs1);

        await Barrier(pat, manager);
        await Barrier(manager, quinn);
        Assert.DoesNotContain(manager.Events, e => e.ActorId == "mallory");

        await WithDb(async ctx =>
        {
            ctx.Players.Remove(await ctx.Players.SingleAsync(p => p.GamespaceId == Gs1 && p.SubjectId == "pat", Ct));
            await ctx.SaveChangesAsync(Ct);
        });
        await Evict("pat", Gs1);

        await manager.WaitFor(1, e => e.ActorId == "pat" && e.Action == "PRESENCE.DEPARTED");
        await quinn.Connection.InvokeAsync("Greet", Gs1, Ct);
        await Flush(pat);
        Assert.DoesNotContain(pat.Events, e => e.ActorId == "quinn" && e.Action == "PRESENCE.GREETED");
        await Assert.ThrowsAsync<HubException>(() => pat.Connection.InvokeAsync("Greet", Gs1, Ct));
    }

    [Fact]
    public async Task EvictKeepsAGamespaceManagerWhosePlayerRowIsRemoved()
    {
        var manager = await Join("mgr", Gs1);
        var pat = await Join("pat", Gs1);

        await WithDb(async ctx =>
        {
            ctx.Players.Remove(await ctx.Players.SingleAsync(p => p.GamespaceId == Gs1 && p.SubjectId == "mgr", Ct));
            await ctx.SaveChangesAsync(Ct);
        });
        await Evict("mgr", Gs1);

        await Barrier(pat, manager);
        Assert.DoesNotContain(pat.Events, e => e.ActorId == "mgr" && e.Action == "PRESENCE.DEPARTED");
    }

    [Fact]
    public async Task ListenThatOverlapsARemovalIsBackedOut()
    {
        var carol = await Join("carol", Ws1);
        var bob = await Connect("bob");

        // bob is removed and evicted right after Listen's first access check passes
        OnceAfterCanInteract("bob", Ws1, async () =>
        {
            await RemoveWorker("bob", Ws1);
            await Evict("bob", Ws1);
        });
        await Assert.ThrowsAsync<HubException>(() => bob.Connection.InvokeAsync("Listen", Ws1, Ct));

        await carol.Connection.InvokeAsync("Greet", Ws1, Ct);
        await Flush(bob);
        Assert.DoesNotContain(bob.Events, e => e.ActorId == "carol");
    }

    [Fact]
    public async Task ListenIsBackedOutWhenItsSecondCheckThrows()
    {
        var carol = await Join("carol", Ws1);
        var bob = await Connect("bob");

        // bob is removed and evicted after the first check, then the second check fails outright
        OnceAfterCanInteract("bob", Ws1, async () =>
        {
            await RemoveWorker("bob", Ws1);
            await Evict("bob", Ws1);
            OnceAfterCanInteract("bob", Ws1, () => Task.FromException(new InvalidOperationException("database unavailable")));
        });
        await Assert.ThrowsAsync<HubException>(() => bob.Connection.InvokeAsync("Listen", Ws1, Ct));

        await carol.Connection.InvokeAsync("Greet", Ws1, Ct);
        await Flush(bob);
        Assert.DoesNotContain(bob.Events, e => e.ActorId == "carol");
        Assert.DoesNotContain(_app.Services.GetRequiredService<HubCache>().Connections.Values, c => c.ProfileId == "bob");
    }

    [Fact]
    public async Task EvictLeavesAConnectionThatMovedToAnotherChannel()
    {
        var carol = await Join("carol", Ws2);
        var bob = await Join("bob", Ws1);
        await RemoveWorker("bob", Ws1);

        // bob switches to ws2 while Evict is checking his ws1 access
        OnceAfterCanInteract("bob", Ws1, () => bob.Connection.InvokeAsync("Listen", Ws2, Ct));
        await Evict("bob", Ws1);

        await bob.Connection.InvokeAsync("Greet", Ws2, Ct);
        await carol.WaitFor(1, e => e.ActorId == "bob" && e.Action == "PRESENCE.GREETED");
        await carol.Connection.InvokeAsync("Greet", Ws2, Ct);
        await bob.WaitFor(1, e => e.ActorId == "carol" && e.Action == "PRESENCE.GREETED");
    }

    private static async Task AssertEveryBroadcastRejected(HubClient client, string channel)
    {
        var c = client.Connection;
        await Assert.ThrowsAsync<HubException>(() => c.InvokeAsync("Greet", channel, Ct));
        await Assert.ThrowsAsync<HubException>(() => c.InvokeAsync("CursorChanged", channel, new object[0], Ct));
        await Assert.ThrowsAsync<HubException>(() => c.InvokeAsync("Edited", channel, new object[0], Ct));
        await Assert.ThrowsAsync<HubException>(() =>
            c.InvokeAsync("TemplateMessage", "TEMPLATE.ADDED", new { id = "t1", name = "x", workspaceId = channel }, Ct));
    }

    /// <summary>
    /// Has a member send a Greet and waits for the receiver to get it, so anything
    /// sent earlier has already been delivered.
    /// </summary>
    private static async Task Barrier(HubClient sender, HubClient receiver)
    {
        string channel = sender.Channel;
        await sender.Connection.InvokeAsync("Greet", channel, Ct);
        await receiver.WaitFor(1, e => e.ActorId == sender.Id && e.Action == "PRESENCE.GREETED");
    }

    /// <summary>
    /// Sends a marker straight to one connection and waits for it. A connection gets
    /// its messages in order, so anything sent to it earlier has arrived by then.
    /// </summary>
    private async Task Flush(HubClient client)
    {
        var hub = _app.Services.GetRequiredService<IHubContext<AppHub, IHubEvent>>();
        string marker = Guid.NewGuid().ToString("n");
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AppConstants.SubjectClaimName, marker)]));
        await hub.Clients.Client(client.Connection.ConnectionId).PresenceEvent(new BroadcastEvent(principal, "TEST.MARKER"));
        await client.WaitFor(1, e => e.ActorId == marker);
    }

    private (string Subject, string Channel, Func<Task> Action)? _hook;

    /// <summary>Runs an action once, right after the next CanInteract(subject, channel) returns.</summary>
    private void OnceAfterCanInteract(string subjectId, string channelId, Func<Task> action) =>
        _hook = (subjectId, channelId, action);

    private Task AfterCanInteract(string subjectId, string channelId)
    {
        if (_hook is not { } hook || hook.Subject != subjectId || hook.Channel != channelId)
            return Task.CompletedTask;
        _hook = null;
        return hook.Action();
    }

    private Task RemoveWorker(string subjectId, string workspaceId) => WithDb(async ctx =>
    {
        ctx.Workers.Remove(await ctx.Workers.SingleAsync(w => w.WorkspaceId == workspaceId && w.SubjectId == subjectId, Ct));
        await ctx.SaveChangesAsync(Ct);
    });

    private async Task Evict(string subjectId, string channelId)
    {
        using var scope = _app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<HubChannels>().Evict(subjectId, channelId);
    }

    private async Task WithDb(Func<TopoMojoDbContext, Task> action)
    {
        using var scope = _app.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<TopoMojoDbContext>());
    }

    private async Task<HubClient> Join(string id, string channel, bool admin = false)
    {
        var client = await Connect(id, admin);
        await client.Connection.InvokeAsync("Listen", channel, Ct);
        client.Channel = channel;
        return client;
    }

    private async Task<HubClient> Connect(string id, bool admin = false)
    {
        var server = _app.GetTestServer();
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "hub"), o =>
            {
                o.Transports = HttpTransportType.LongPolling;
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
                o.Headers[TestAuthHandler.Header] = admin ? $"{id}|Administrator" : $"{id}|User";
            })
            .Build();

        var client = new HubClient(id, connection);
        _clients.Add(client);
        await connection.StartAsync(Ct);
        return client;
    }

    /// <summary>An IUserStore that calls a hook after each CanInteract, to line up races.</summary>
    public class HookedUserStore : DispatchProxy
    {
        private IUserStore _inner;
        private Func<string, string, Task> _after;

        public static IUserStore Create(IUserStore inner, Func<string, string, Task> after)
        {
            var store = Create<IUserStore, HookedUserStore>();
            var proxy = (HookedUserStore)(object)store;
            proxy._inner = inner;
            proxy._after = after;
            return store;
        }

        protected override object Invoke(MethodInfo method, object[] args)
        {
            object result = method.Invoke(_inner, args);
            return method.Name == nameof(IUserStore.CanInteract)
                ? After((Task<bool>)result, (string)args[0], (string)args[1])
                : result;
        }

        private async Task<bool> After(Task<bool> result, string subjectId, string channelId)
        {
            bool allowed = await result;
            await _after(subjectId, channelId);
            return allowed;
        }
    }

    private sealed record HubEvent(string Method, string Action, string ActorId, JsonElement Model);

    private sealed class HubClient
    {
        private readonly ConcurrentQueue<HubEvent> _events = new();
        private readonly SemaphoreSlim _signal = new(0);

        public HubClient(string id, HubConnection connection)
        {
            Id = id;
            Connection = connection;
            foreach (string method in new[] { "PresenceEvent", "DocumentEvent", "TemplateEvent" })
                connection.On<JsonElement>(method, e =>
                {
                    _events.Enqueue(new HubEvent(
                        method,
                        e.GetProperty("action").GetString(),
                        e.GetProperty("actor").GetProperty("id").GetString(),
                        e.TryGetProperty("model", out var model) ? model : default
                    ));
                    _signal.Release();
                });
        }

        public string Id { get; }
        public string Channel { get; set; }
        public HubConnection Connection { get; }
        public IReadOnlyCollection<HubEvent> Events => _events.ToArray();

        public async Task<HubEvent[]> WaitFor(int count, Func<HubEvent, bool> match)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var found = _events.Where(match).ToArray();
                if (found.Length >= count)
                    return found;
                await _signal.WaitAsync(cts.Token);
            }
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    /// <summary>Authenticates from an "id|role" header in place of a hub ticket.</summary>
    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";
        public const string Header = "X-Test-User";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string value = Request.Headers[Header];
            if (string.IsNullOrEmpty(value))
                return Task.FromResult(AuthenticateResult.NoResult());

            string[] parts = value.Split('|');
            var identity = new ClaimsIdentity(
                [
                    new Claim(AppConstants.SubjectClaimName, parts[0]),
                    new Claim(AppConstants.NameClaimName, parts[0]),
                    new Claim(AppConstants.RoleClaimName, parts[1]),
                ],
                SchemeName, AppConstants.NameClaimName, AppConstants.RoleClaimName
            );
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}
