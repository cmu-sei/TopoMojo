// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Templates;

/// <summary>A host whose hypervisor is Proxmox-shaped: templates are template VMs, not disk files.</summary>
public class ProxmoxTemplateFactory : TopoMojoAppFactory
{
    public ProxmoxTemplateFactory() : base(HypervisorFlavor.Proxmox)
    {
    }
}

/// <summary>
/// The template routes whose result depends on the hypervisor: Proxmox templates name a template VM, which
/// unlink and clone repoint, and its guest settings are split on line breaks only.
/// </summary>
public class ProxmoxTemplateTests(DatabaseFixture fixture, ProxmoxTemplateFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<ProxmoxTemplateFactory>
{
    private static readonly JsonSerializerOptions DetailJson = new(JsonSerializerDefaults.Web);

    /// <summary>The template VM the seeded Proxmox templates are built from.</summary>
    private const string TemplateVm = "debian-12-template";

    private async Task<(Data.Workspace Workspace, Data.Template Template)> SeedProxmoxTemplate()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id, detail: TestData.ProxmoxDetail(TemplateVm), published: true);
        await Seed(workspace, template);

        return (workspace, template);
    }

    private async Task<VmTemplate> StoredDetail(string id) => JsonSerializer.Deserialize<VmTemplate>(
        await ReadBack(db => db.Templates.Where(t => t.Id == id).Select(t => t.Detail).SingleAsync(Ct)), DetailJson);

    [Fact]
    public async Task Unlink_points_the_copy_at_a_template_vm_named_for_it_built_from_the_parents()
    {
        var (_, root) = await SeedProxmoxTemplate();
        var (workspace, linked) = await SeedLinkedTemplate(root);
        var worker = await Actor().WorkerOn(workspace.Id, Permission.Editor).SeedAsync(Ct);

        var response = await Client(worker).PostAsync(
            "api/template/unlink", Body(new TemplateLink { TemplateId = linked.Id, WorkspaceId = workspace.Id }), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var detail = await StoredDetail(linked.Id);
        Assert.Equal((linked.Id, TemplateVm), (detail.Template, detail.ParentTemplate));
    }

    [Fact]
    public async Task Clone_points_the_copy_at_a_template_vm_named_for_it_built_from_the_sources()
    {
        var (_, source) = await SeedProxmoxTemplate();
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var clone = await Read<TemplateDetail>(await Client(admin).PostAsync(
            "api/template/clone", Body(new TemplateClone { Id = source.Id }), Ct));

        var detail = await StoredDetail(clone.Id);
        Assert.Equal((clone.Id, TemplateVm), (detail.Template, detail.ParentTemplate));
    }

    [Fact]
    public async Task Delete_of_a_template_of_its_own_sends_its_template_vm_for_deletion()
    {
        var (workspace, template) = await SeedProxmoxTemplate();
        var worker = await Actor().WorkerOn(workspace.Id, Permission.Editor).SeedAsync(Ct);

        var response = await Client(worker).DeleteAsync($"api/template/{template.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        var deleted = (VmTemplate)Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteDisks), workspace.Id)).Args[0];
        Assert.Equal((TemplateVm, 0), (deleted.Template, deleted.Disks.Length));
    }

    /// <summary>Proxmox keeps a semicolon inside a value; only line breaks separate its guest settings.</summary>
    [Fact]
    public async Task Health_check_sends_the_guest_settings_split_on_line_breaks_only()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id, detail: TestData.ProxmoxDetail(TemplateVm));
        template.Guestinfo = "a=1;b=2\nc=3";
        await Seed(workspace, template);

        await AssertStatus(HttpStatusCode.OK, await Client().GetAsync($"api/healthz/{template.Id}", Ct));

        var sent = (VmTemplate)Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.Refresh), workspace.Id)).Args[0];
        Assert.Equal([("guestinfo.a", "1;b=2"), ("guestinfo.c", "3")], sent.GuestSettings.Select(g => (g.Key, g.Value)));
    }
}
