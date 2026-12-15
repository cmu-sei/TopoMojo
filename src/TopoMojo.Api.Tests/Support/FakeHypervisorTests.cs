// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TopoMojo.Hypervisor;
using TopoMojo.Hypervisor.Proxmox;
using TopoMojo.Hypervisor.vSphere;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// The fake answers the hypervisor questions the API turns into paths and settings the same way the real
/// services do, so a test that asserts a path or a separator asserts what production would write.
/// </summary>
public class FakeHypervisorTests
{
    public static TheoryData<string, string> IsoNames => new()
    {
        { "0123456789abcdef0123456789abcdef", "ubuntu.iso" },
        { Guid.Empty.ToString(), "Windows Server 2022.iso" },
        { "5cd41cbe-3f7b-4bd0-a1f6-f4d1e2a3b4c5", "tools [v2].iso" },
        { "abc/def", "..\\evil.iso" },
        { "abc", "C:\\fakepath\\disk image.iso" },
    };

    private static HypervisorServiceConfiguration Options() => new()
    {
        TicketUrlHandler = "querystring",
        IsoStore = "[topomojo] iso/",
        IsoScopeSeparator = "__",
    };

    private static HypervisorServiceConfiguration ProxmoxOptions()
    {
        var options = Options();
        options.Url = "https://pve.invalid:8006";
        return options;
    }

    // Each real service starts a deployment worker (and Proxmox its session loops) that nothing stops, so
    // the tests share one of each instead of starting a pair per row.
    private static readonly Lazy<IHypervisorService> SharedVSphere = new(() => new VSphereHypervisorService(
        Options(), NullLoggerFactory.Instance, new StubHttpClientFactory(new StubHttpMessageHandler())));

    private static readonly Lazy<IHypervisorService> SharedProxmox = new(() => new ProxmoxHypervisorService(
        ProxmoxOptions(),
        Substitute.For<IProxmoxNameService>(),
        Substitute.For<IProxmoxVlanManager>(),
        NullLoggerFactory.Instance,
        new Random(0),
        new StubHttpClientFactory(new StubHttpMessageHandler())));

    private static IHypervisorService RealVSphere() => SharedVSphere.Value;

    /// <summary>
    /// A real Proxmox service, which builds its client in the constructor and so needs a host name. Its
    /// session loops reach only this handler, which no other test shares.
    /// </summary>
    private static IHypervisorService RealProxmox() => SharedProxmox.Value;

    [Theory]
    [MemberData(nameof(IsoNames))]
    public void Iso_paths_match_the_real_vsphere_service(string scope, string file)
    {
        var real = RealVSphere();
        var fake = new FakeHypervisor(HypervisorFlavor.VSphere, Options());

        Assert.Equal(Outcome(() => real.GetIsoStorePath(scope, file)), Outcome(() => fake.GetIsoStorePath(scope, file)));
        Assert.Equal(Outcome(() => real.GetIsoStorePathCandidates(scope, file)), Outcome(() => fake.GetIsoStorePathCandidates(scope, file)));
        Assert.Equal(Outcome(() => real.GetIsoDatastorePath(scope, file)), Outcome(() => fake.GetIsoDatastorePath(scope, file)));
    }

    [Theory]
    [MemberData(nameof(IsoNames))]
    public void Iso_paths_match_the_real_proxmox_service(string scope, string file)
    {
        var real = RealProxmox();
        var fake = new FakeHypervisor(HypervisorFlavor.Proxmox, ProxmoxOptions());

        Assert.Equal(Outcome(() => real.GetIsoStorePath(scope, file)), Outcome(() => fake.GetIsoStorePath(scope, file)));
        Assert.Equal(Outcome(() => real.GetIsoStorePathCandidates(scope, file)), Outcome(() => fake.GetIsoStorePathCandidates(scope, file)));
        Assert.Equal(Outcome(() => real.GetIsoDatastorePath(scope, file)), Outcome(() => fake.GetIsoDatastorePath(scope, file)));
    }

    /// <summary>What a path function returns, or the exception it throws, as one comparable string.</summary>
    private static string Outcome(Func<object> path)
    {
        try
        {
            object value = path();
            return value is string one ? one : string.Join(" | ", (System.Collections.Generic.IEnumerable<string>)value);
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    [Theory]
    [InlineData(HypervisorFlavor.VSphere)]
    [InlineData(HypervisorFlavor.Proxmox)]
    public async Task A_vm_the_service_does_not_hold_loads_as_the_real_service_answers_it(HypervisorFlavor flavor)
    {
        var real = flavor == HypervisorFlavor.Proxmox ? RealProxmox() : RealVSphere();
        var fake = new FakeHypervisor(flavor, flavor == HypervisorFlavor.Proxmox ? ProxmoxOptions() : Options());
        string id = TestData.NewId();

        var expected = await real.Load(id);
        var actual = await fake.Load(id);

        Assert.Equal(
            (expected is null, expected?.Id, expected?.Name, expected?.HypervisorType),
            (actual is null, actual?.Id, actual?.Name, actual?.HypervisorType));
    }

    [Theory]
    [InlineData(HypervisorFlavor.VSphere)]
    [InlineData(HypervisorFlavor.Proxmox)]
    public async Task The_console_of_a_vm_the_service_does_not_hold_matches_the_real_service(HypervisorFlavor flavor)
    {
        var real = flavor == HypervisorFlavor.Proxmox ? RealProxmox() : RealVSphere();
        var fake = new FakeHypervisor(flavor, flavor == HypervisorFlavor.Proxmox ? ProxmoxOptions() : Options());
        string id = TestData.NewId();

        var expected = await real.Display(id);
        var actual = await fake.Display(id);

        Assert.Equal(
            (expected.Id, expected.Name, expected.IsolationId, expected.Url, expected.Ticket, expected.State, expected.Error),
            (actual.Id, actual.Name, actual.IsolationId, actual.Url, actual.Ticket, actual.State, actual.Error));
        Assert.Equivalent(expected.Activity, actual.Activity, strict: true);
    }

    [Fact]
    public void Guest_setting_separators_match_the_real_services()
    {
        Assert.Equal(RealVSphere().GuestSettingSeparators, new FakeHypervisor(HypervisorFlavor.VSphere).GuestSettingSeparators);
        Assert.Equal(RealProxmox().GuestSettingSeparators, new FakeHypervisor(HypervisorFlavor.Proxmox).GuestSettingSeparators);
    }

    [Fact]
    public async Task A_deployed_vm_is_found_by_its_tag_at_once()
    {
        var fake = new FakeHypervisor(HypervisorFlavor.VSphere);
        string tag = TestData.NewId();
        fake.AddVm("kali", tag);

        var found = await fake.Find(tag);

        Assert.Equal($"kali#{tag}", Assert.Single(found).Name);
        Assert.Single(fake.CallsTo(nameof(IHypervisorService.Find), tag));
    }

    [Fact]
    public async Task An_injected_failure_comes_back_as_a_faulted_task_for_its_key_only()
    {
        var fake = new FakeHypervisor(HypervisorFlavor.VSphere);
        string tag = TestData.NewId();
        fake.FailWhen(nameof(IHypervisorService.DeleteAll), tag, new InvalidOperationException("boom"));

        // As from the real async services: the call returns, and the task it returns is faulted.
        var failed = fake.DeleteAll(tag);
        Assert.True(failed.IsFaulted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed);
        await fake.DeleteAll(TestData.NewId());

        Assert.Equal(2, fake.Calls.Count(c => c.Method == nameof(IHypervisorService.DeleteAll)));
    }
}
