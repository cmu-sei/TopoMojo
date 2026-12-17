// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Collections.Generic;
using System.Threading.Tasks;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;
using HypervisorVm = TopoMojo.Hypervisor.Vm;

namespace TopoMojo.Api.Tests.Features.Vm;

/// <summary>
/// <c>GET api/vm-console/{id}</c> rewrites the hypervisor's console url for the browser according to the
/// hypervisor's <c>TicketUrlHandler</c>. Each handler is a host of its own, because the options are read
/// at startup.
/// </summary>
public abstract class VmConsoleUrlTestBase(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    /// <summary>The url the hypervisor answers with: a ticket on an internal ESX host.</summary>
    protected const string HypervisorUrl = "wss://esx1.example.test/ticket/abc";

    /// <summary>The host the browser reached TopoMojo on.</summary>
    protected const string AppHost = "topomojo.apps.test";

    protected async Task<string> ConsoleUrl()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id, name: $"vm{TestData.Short()}");
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(workspace, template, gamespace);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);
        HypervisorVm vm = Hypervisor.AddVm(template.Name, gamespace.Id);
        Hypervisor.SetConsole(vm.Id, TestData.VmConsole(vm, HypervisorUrl));

        var console = await Read<VmConsole>(await Client(player).GetAsync($"http://{AppHost}/api/vm-console/{vm.Id}", Ct));

        return console.Url;
    }
}

/// <summary>The default handler, querystring, with <c>Core:ConsoleHost</c> set.</summary>
public class ConsoleHostFactory : TopoMojoAppFactory
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings() =>
        [new("Core:ConsoleHost", "console.example.test")];
}

public class ExternalDomainConsoleFactory : TopoMojoAppFactory
{
    public ExternalDomainConsoleFactory() => Hypervisor.Options.TicketUrlHandler = "external-domain";
}

public class HostMapConsoleFactory : TopoMojoAppFactory
{
    public HostMapConsoleFactory()
    {
        Hypervisor.Options.TicketUrlHandler = "host-map";
        Hypervisor.Options.TicketUrlHostMap = new() { ["esx1.example.test"] = "mks1.example.test" };
    }
}

public class NoneConsoleFactory : TopoMojoAppFactory
{
    public NoneConsoleFactory() => Hypervisor.Options.TicketUrlHandler = "none";
}

public class LocalAppConsoleFactory : TopoMojoAppFactory
{
    public LocalAppConsoleFactory() => Hypervisor.Options.TicketUrlHandler = "local-app";
}

public class ConsoleHostUrlTests(DatabaseFixture fixture, ConsoleHostFactory factory)
    : VmConsoleUrlTestBase(fixture, factory), IClassFixture<ConsoleHostFactory>
{
    [Fact]
    public async Task Console_url_is_moved_to_the_console_host_and_names_the_vm_host_in_the_query()
    {
        Assert.Equal("wss://console.example.test/ticket/abc?vmhost=esx1.example.test", await ConsoleUrl());
    }
}

public class ExternalDomainConsoleUrlTests(DatabaseFixture fixture, ExternalDomainConsoleFactory factory)
    : VmConsoleUrlTestBase(fixture, factory), IClassFixture<ExternalDomainConsoleFactory>
{
    [Fact]
    public async Task Console_url_puts_the_internal_host_name_under_the_apps_domain()
    {
        Assert.Equal("wss://esx1.apps.test/ticket/abc", await ConsoleUrl());
    }
}

public class HostMapConsoleUrlTests(DatabaseFixture fixture, HostMapConsoleFactory factory)
    : VmConsoleUrlTestBase(fixture, factory), IClassFixture<HostMapConsoleFactory>
{
    [Fact]
    public async Task Console_url_host_is_replaced_by_its_mapped_host()
    {
        Assert.Equal("wss://mks1.example.test/ticket/abc", await ConsoleUrl());
    }
}

public class NoneConsoleUrlTests(DatabaseFixture fixture, NoneConsoleFactory factory)
    : VmConsoleUrlTestBase(fixture, factory), IClassFixture<NoneConsoleFactory>
{
    [Fact]
    public async Task Console_url_is_left_as_the_hypervisor_gave_it()
    {
        Assert.Equal(HypervisorUrl, await ConsoleUrl());
    }
}

public class LocalAppConsoleUrlTests(DatabaseFixture fixture, LocalAppConsoleFactory factory)
    : VmConsoleUrlTestBase(fixture, factory), IClassFixture<LocalAppConsoleFactory>
{
    /// <summary>With no path base the app host and the internal host name are joined with no separator.</summary>
    [Fact]
    public async Task Console_url_host_is_the_app_host_followed_directly_by_the_internal_host_name()
    {
        Assert.Equal("wss://topomojo.apps.testesx1/ticket/abc", await ConsoleUrl());
    }
}
