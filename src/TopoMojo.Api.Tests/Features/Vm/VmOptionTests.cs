// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;
using HypervisorVm = TopoMojo.Hypervisor.Vm;

namespace TopoMojo.Api.Tests.Features.Vm;

/// <summary>A host started with <c>Core:AllowUnprivilegedVmReconfigure</c> on.</summary>
public class UnprivilegedReconfigureFactory : TopoMojoAppFactory
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new("Core:AllowUnprivilegedVmReconfigure", "true")];
}

/// <summary>A host started with <c>Core:AllowPrivilegedNetworkIsolationExemption</c> on.</summary>
public class NetworkIsolationExemptionFactory : TopoMojoAppFactory
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new("Core:AllowPrivilegedNetworkIsolationExemption", "true")];
}

/// <summary>Seeding shared by the option tests: a gamespace VM and a caller playing in it.</summary>
public abstract class VmOptionTestBase(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    protected async Task<(Data.Gamespace Gamespace, HypervisorVm Vm, TestActor Player)> SeedPlayedVm(UserRole role = UserRole.User)
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id, name: $"vm{TestData.Short()}");
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(workspace, template, gamespace);
        var player = await Actor().WithRole(role).PlayerOn(gamespace.Id).SeedAsync(Ct);

        return (gamespace, Hypervisor.AddVm(template.Name, gamespace.Id), player);
    }

    protected Task<HttpResponseMessage> ChangeNet(TestActor caller, HypervisorVm vm, string net) =>
        Client(caller).PutAsync($"api/vm/{vm.Id}/change", Body(new VmKeyValue { Key = "net", Value = net }), Ct);
}

public class UnprivilegedReconfigureTests(DatabaseFixture fixture, UnprivilegedReconfigureFactory factory)
    : VmOptionTestBase(fixture, factory), IClassFixture<UnprivilegedReconfigureFactory>
{
    [Fact]
    public async Task Reconfigure_lets_a_player_set_a_net_without_a_tag()
    {
        var (_, vm, player) = await SeedPlayedVm();

        var response = await ChangeNet(player, vm, "bridge-net");

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal("bridge-net", ((VmKeyValue)Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.ChangeConfiguration), vm.Id)).Args[1]).Value);
    }

    [Fact]
    public async Task Nets_for_a_player_include_the_nets_without_a_tag()
    {
        var (gamespace, vm, player) = await SeedPlayedVm();
        Hypervisor.SetNets(gamespace.Id, $"lan#{gamespace.Id}", "bridge-net");

        var options = await Read<VmOptions>(await Client(player).GetAsync($"api/vm/{vm.Id}/nets", Ct));

        Assert.Equal([$"lan#{gamespace.Id}", "bridge-net"], options.Net);
    }
}

public class NetworkIsolationExemptionTests(DatabaseFixture fixture, NetworkIsolationExemptionFactory factory)
    : VmOptionTestBase(fixture, factory), IClassFixture<NetworkIsolationExemptionFactory>
{
    [Fact]
    public async Task Reconfigure_by_a_builder_is_privileged()
    {
        var (_, vm, builder) = await SeedPlayedVm(UserRole.Builder);

        await AssertStatus(HttpStatusCode.OK, await ChangeNet(builder, vm, "bridge-net"));

        Assert.True((bool)Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.ChangeConfiguration), vm.Id)).Args[2]);
    }

    [Fact]
    public async Task Reconfigure_by_a_player_who_is_not_a_builder_stays_unprivileged()
    {
        var (gamespace, vm, player) = await SeedPlayedVm();

        await AssertStatus(HttpStatusCode.OK, await ChangeNet(player, vm, $"lan#{gamespace.Id}"));

        Assert.False((bool)Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.ChangeConfiguration), vm.Id)).Args[2]);
    }

    /// <summary>The exemption is for Builders: it does not open shared nets to a player.</summary>
    [Fact]
    public async Task Reconfigure_still_refuses_a_player_a_net_without_a_tag()
    {
        var (_, vm, player) = await SeedPlayedVm();

        var response = await ChangeNet(player, vm, "bridge-net");

        await AssertError(HttpStatusCode.BadRequest, "ActionForbidden", response);
    }
}
