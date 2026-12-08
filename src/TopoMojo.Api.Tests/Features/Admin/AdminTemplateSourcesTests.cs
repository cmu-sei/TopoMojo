// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Threading.Tasks;
using TopoMojo.Api.Controllers;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Admin;

/// <summary>
/// With <c>Core:EnableTemplateSources</c> on, <c>api/admin/template-sources</c> lists what the hypervisor
/// holds and names each source's workspace and template from the database.
/// </summary>
public class AdminTemplateSourcesTests(DatabaseFixture fixture, TemplateSourcesEnabledFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<TemplateSourcesEnabledFactory>
{
    [Fact]
    public async Task Features_report_template_sources_enabled()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var features = await Read<AdminFeatures>(await Client(admin).GetAsync("api/admin/features", Ct));

        Assert.True(features.TemplateSources);
    }

    [Fact]
    public async Task Template_sources_name_the_workspace_and_template_each_source_belongs_to()
    {
        var admin = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);
        var workspace = TestData.Workspace(name: $"Range {TestData.Short()}");
        var template = TestData.Template(workspace.Id, name: "kali");
        await Seed(workspace, template);
        factory.Hypervisor.TemplateSources =
        [
            new TemplateSource { Name = "folder", WorkspaceId = workspace.Id },
            new TemplateSource { Name = "disk", WorkspaceId = workspace.Id, TemplateId = template.Id },
        ];

        var report = await Read<TemplateSourceReport>(await Client(admin).GetAsync("api/admin/template-sources", Ct));

        Assert.Equal((true, "disks"), (report.Enabled, report.Field));
        Assert.Equal(
            [$"folder {workspace.Name} ", $"disk {workspace.Name} kali"],
            report.Sources.Select(s => $"{s.Name} {s.WorkspaceName} {s.TemplateName}"));
    }
}
