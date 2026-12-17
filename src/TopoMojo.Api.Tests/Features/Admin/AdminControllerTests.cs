// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using TopoMojo.Api.Controllers;
using TopoMojo.Api.Hubs;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Admin;

/// <summary>
/// <c>AdminController</c> carries <c>AdminOnlyPolicy</c> on the class, so every route requires the
/// <c>role</c> claim Administrator, which the claims transformation sets from the stronger of the app role
/// and the identity provider's role.
/// </summary>
public class AdminControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    /// <summary>The identity provider's roles claim naming the administrator role in the default map.</summary>
    private const string IdpAdministratorClaim = """realm_access={"roles":["administrator"]}""";


    [Theory]
    [InlineData("POST", "api/admin/announce")]
    [InlineData("POST", "api/admin/export")]
    [InlineData("GET", "api/admin/import")]
    [InlineData("POST", "api/admin/download")]
    [InlineData("POST", "api/admin/upload")]
    [InlineData("GET", "api/admin/live")]
    [InlineData("GET", "api/admin/capacity")]
    [InlineData("POST", "api/admin/janitor")]
    [InlineData("POST", "api/admin/janitor/idlewsvms")]
    [InlineData("GET", "api/admin/log")]
    [InlineData("POST", "api/admin/background")]
    [InlineData("DELETE", "api/admin/background")]
    [InlineData("GET", "api/admin/isos")]
    [InlineData("GET", "api/admin/features")]
    [InlineData("GET", "api/admin/template-sources")]
    public async Task Every_admin_route_is_forbidden_for_a_creator(string method, string route)
    {
        var creator = await Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

        await AssertForbidden(() => Client(creator).SendAsync(Request(method, route), Ct));
    }

    [Fact]
    public async Task Features_are_allowed_for_an_administrator_by_app_role()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var features = await Read<AdminFeatures>(await Client(admin).GetAsync("api/admin/features", Ct));

        Assert.False(features.TemplateSources);
    }

    /// <summary>The identity provider's role reaches the policy through the claims transformation.</summary>
    [Fact]
    public async Task Features_are_allowed_for_a_user_the_identity_provider_makes_an_administrator()
    {
        var user = await Actor().SeedAsync(Ct);
        var client = NewClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, user.Id);
        client.DefaultRequestHeaders.Add(TestAuthHandler.JsonClaimHeader, IdpAdministratorClaim);

        var response = await client.GetAsync("api/admin/features", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Features_are_forbidden_for_a_user_the_identity_provider_makes_a_creator()
    {
        var user = await Actor().SeedAsync(Ct);
        var client = NewClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, user.Id);
        client.DefaultRequestHeaders.Add(TestAuthHandler.JsonClaimHeader, """realm_access={"roles":["creator"]}""");

        var response = await client.GetAsync("api/admin/features", Ct);

        await AssertStatus(HttpStatusCode.Forbidden, response);
    }

    [Fact]
    public async Task Announce_sends_the_text_to_every_connected_client()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var listener = await Actor().SeedAsync(Ct);
        string text = $"announcement {TestData.NewId()}";
        var received = new TaskCompletionSource<Announcement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hub = HubConnectionFor($"hub?access_token={await UserTicket(listener)}");
        hub.On<Announcement>(nameof(IHubEvent.GlobalEvent), e =>
        {
            if (e.Model == text)
                received.TrySetResult(e);
        });
        await hub.StartAsync(Ct);

        var response = await Client(admin).PostAsync("api/admin/announce", Body(text), Ct);

        Assert.True(await Read<bool>(response));
        var announcement = await received.Task.WaitAsync(Waits.Budget, Ct);
        Assert.Equal(("GLOBAL.ANNOUNCE", admin.Id, admin.Name), (announcement.Action, announcement.Actor.Id, announcement.Actor.Name));
    }

    [Fact]
    public async Task Live_lists_a_hub_connection_that_listens_on_a_channel()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var workspace = TestData.Workspace();
        await Seed(workspace);
        var listener = await Actor().WorkerOn(workspace.Id).SeedAsync(Ct);
        await using var hub = HubConnectionFor($"hub?access_token={await UserTicket(listener)}");
        await hub.StartAsync(Ct);
        await hub.InvokeAsync("Listen", workspace.Id, Ct);

        var connections = await Read<CachedConnection[]>(await Client(admin).GetAsync("api/admin/live", Ct));

        Assert.Contains((listener.Id, listener.Name, workspace.Id), connections.Select(c => (c.ProfileId, c.ProfileName, c.Room)));
    }

    [Fact]
    public async Task Capacity_answers_the_hypervisors_figures_to_an_administrator()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var capacity = await Read<HypervisorCapacity>(await Client(admin).GetAsync("api/admin/capacity", Ct));

        Assert.Equal(("fake", FakeHypervisor.CapacityNodeId), (capacity.Provider, Assert.Single(capacity.Nodes).Id));
    }

    [Fact]
    public async Task Isos_list_every_iso_the_hypervisor_holds()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        string iso = $"{TestData.NewId()}.iso";
        Hypervisor.SetIsos(TestData.NewId(), iso);

        var options = await Read<VmOptions>(await Client(admin).GetAsync("api/admin/isos", Ct));

        Assert.Contains(iso, options.Iso);
    }

    [Fact]
    public async Task Template_sources_report_disabled_when_the_feature_is_off()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var report = await Read<TemplateSourceReport>(await Client(admin).GetAsync("api/admin/template-sources", Ct));

        Assert.Equal((false, 0), (report.Enabled, report.Sources.Count));
    }

    /// <summary>
    /// A request with a multipart body for every route that reads one: <c>api/admin/background</c> is
    /// routed only for <c>multipart/form-data</c> (<c>[Consumes]</c>), and the policy refuses every route
    /// before its body is bound.
    /// </summary>
    private static HttpRequestMessage Request(string method, string route) => new(new HttpMethod(method), route)
    {
        Content = method == "GET" ? null : new MultipartFormDataContent { { new StringContent("x"), "text" } }
    };

    private sealed record Announcement(string Action, string Model, TopoMojo.Api.Hubs.Actor Actor);
}
