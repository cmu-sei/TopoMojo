// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using TopoMojo.Hypervisor.Exceptions;
using TopoMojo.Api.Exceptions;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Admin;

/// <summary>
/// The janitor run from <c>api/admin/janitor</c> and <c>api/admin/janitor/idlewsvms</c>, on a host of its
/// own, because the document sweep reads the whole document root.
/// </summary>
/// <remarks>
/// The idle-VM window is the configured expiration (a day) back from now, to twice it: a workspace last
/// active between two days and one day ago has its VMs removed. The workspace sweeps report stale
/// workspaces and always run as a dry run.
/// </remarks>
public class AdminJanitorTests(DatabaseFixture fixture, AdminIsolatedFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AdminIsolatedFactory>
{
    private static readonly object LiveRun = new { dryRun = false };

    [Fact]
    public async Task Idle_vm_cleanup_removes_the_vms_of_a_workspace_idle_for_more_than_a_day()
    {
        var admin = await Admin();
        var (workspace, owner) = await SeedWorkspace(lastActive: TimeSpan.FromHours(36));

        var reports = await Read<JanitorReport[]>(await Client(admin).PostAsync("api/admin/janitor/idlewsvms", Body(LiveRun), Ct));

        var report = Assert.Single(reports);
        Assert.Equal(("IdleWorkspaceVms", workspace.Id, owner.Name, 1), (report.Reason, report.Id, report.OwnerName, report.VmCount));
        Assert.Single(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), workspace.Id));
    }

    [Fact]
    public async Task Idle_vm_cleanup_reports_without_removing_on_a_dry_run()
    {
        var admin = await Admin();
        var (workspace, _) = await SeedWorkspace(lastActive: TimeSpan.FromHours(36));

        var reports = await Read<JanitorReport[]>(await Client(admin).PostAsync("api/admin/janitor/idlewsvms", Body(new { dryRun = true }), Ct));

        Assert.Equal(workspace.Id, Assert.Single(reports).Id);
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), workspace.Id));
    }

    [Fact]
    public async Task Idle_vm_cleanup_leaves_out_a_workspace_active_within_the_day()
    {
        var admin = await Admin();
        var (workspace, _) = await SeedWorkspace(lastActive: TimeSpan.FromHours(2));

        var reports = await Read<JanitorReport[]>(await Client(admin).PostAsync("api/admin/janitor/idlewsvms", Body(LiveRun), Ct));

        Assert.Empty(reports);
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), workspace.Id));
    }

    /// <summary>A workspace idle for longer than twice the expiration was swept by an earlier run.</summary>
    [Fact]
    public async Task Idle_vm_cleanup_leaves_out_a_workspace_idle_for_more_than_two_days()
    {
        var admin = await Admin();
        var (workspace, _) = await SeedWorkspace(lastActive: TimeSpan.FromDays(3));

        var reports = await Read<JanitorReport[]>(await Client(admin).PostAsync("api/admin/janitor/idlewsvms", Body(LiveRun), Ct));

        Assert.Empty(reports);
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), workspace.Id));
    }

    /// <summary>The hypervisor's message is the response's, and its detail goes only to the admin log.</summary>
    [Fact]
    public async Task Idle_vm_cleanup_answers_a_hypervisor_failure_with_its_message()
    {
        var admin = await Admin();
        var (workspace, _) = await SeedWorkspace(lastActive: TimeSpan.FromHours(36));
        string message = $"refused {TestData.Short()}";
        Hypervisor.FailWhen(nameof(IHypervisorService.DeleteAll), workspace.Id, new HypervisorException(message, "host detail"));

        var response = await Client(admin).PostAsync("api/admin/janitor/idlewsvms", Body(LiveRun), Ct);

        await AssertError(HttpStatusCode.BadRequest, message, response);
    }

    [Fact]
    public async Task Cleanup_reports_a_stale_unpublished_workspace_and_keeps_it()
    {
        var admin = await Admin();
        var (workspace, owner) = await SeedWorkspace(lastActive: TimeSpan.FromDays(10));

        var reports = await Read<JanitorReport[]>(await Client(admin).PostAsync("api/admin/janitor", Body(LiveRun), Ct));

        var report = Assert.Single(reports, r => r.Reason == "UnpublishedWorkspace");
        Assert.Equal((workspace.Id, owner.Name), (report.Id, report.OwnerName));
        Assert.True(await ReadBack(db => db.Workspaces.AnyAsync(w => w.Id == workspace.Id, Ct)));
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), workspace.Id));
    }

    [Fact]
    public async Task Cleanup_reports_a_published_workspace_unused_for_a_year_as_inactive_and_keeps_it()
    {
        var admin = await Admin();
        var (workspace, _) = await SeedWorkspace(lastActive: TimeSpan.FromDays(400), published: true);

        var reports = await Read<JanitorReport[]>(await Client(admin).PostAsync("api/admin/janitor", Body(LiveRun), Ct));

        Assert.Equal(workspace.Id, Assert.Single(reports, r => r.Reason == "InactiveWorkspace").Id);
        Assert.True(await ReadBack(db => db.Workspaces.AnyAsync(w => w.Id == workspace.Id, Ct)));
    }

    [Fact]
    public async Task Cleanup_removes_the_document_of_a_workspace_that_no_longer_exists()
    {
        var admin = await Admin();
        var (workspace, _) = await SeedWorkspace(lastActive: TimeSpan.Zero);
        string orphan = TestData.NewId();
        string kept = WriteDocument(workspace.Id);
        string removed = WriteDocument(orphan);

        var reports = await Read<JanitorReport[]>(await Client(admin).PostAsync("api/admin/janitor", Body(LiveRun), Ct));

        Assert.Contains(reports, r => r.Reason == "OrphanedDocument" && r.Id == orphan);
        Assert.DoesNotContain(reports, r => r.Id == workspace.Id);
        Assert.Equal((true, false), (File.Exists(kept), File.Exists(removed)));
    }

    [Fact]
    public async Task Cleanup_reports_an_orphaned_document_and_keeps_it_on_a_dry_run()
    {
        var admin = await Admin();
        string orphan = TestData.NewId();
        string document = WriteDocument(orphan);

        var reports = await Read<JanitorReport[]>(await Client(admin).PostAsync("api/admin/janitor", Body(new { dryRun = true }), Ct));

        Assert.Contains(reports, r => r.Reason == "OrphanedDocument" && r.Id == orphan);
        Assert.True(File.Exists(document));
    }

    /// <summary>A janitor run posted with no body is answered with a 500 and sweeps nothing.</summary>
    [Theory]
    [InlineData("api/admin/janitor")]
    [InlineData("api/admin/janitor/idlewsvms")]
    public async Task Cleanup_without_a_body_answers_a_server_error(string route)
    {
        var admin = await Admin();
        var (workspace, _) = await SeedWorkspace(lastActive: TimeSpan.FromHours(36));
        string document = WriteDocument(TestData.NewId());

        var response = await Client(admin).PostAsync(route, null, Ct);

        await AssertError(HttpStatusCode.InternalServerError, "Error", response);
        Assert.True(File.Exists(document));
        Assert.Empty(Hypervisor.CallsTo(nameof(IHypervisorService.DeleteAll), workspace.Id));
    }

    [Fact]
    public async Task Log_lists_the_errors_the_host_answered()
    {
        var admin = await Admin();
        string message = await FailACleanup(admin);

        var errors = await Read<TimestampedException[]>(await Client(admin).GetAsync("api/admin/log", Ct));

        Assert.Contains(errors, e => e.Message == $"{message} host detail");
    }

    [Fact]
    public async Task Log_leaves_out_errors_before_the_time_given()
    {
        var admin = await Admin();
        string message = await FailACleanup(admin);
        string since = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("o"));

        var errors = await Read<TimestampedException[]>(await Client(admin).GetAsync($"api/admin/log?since={since}", Ct));

        Assert.DoesNotContain(errors, e => e.Message.StartsWith(message, StringComparison.Ordinal));
    }

    private Task<TestActor> Admin() => Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

    /// <summary>A workspace with one template and a manager, last active <paramref name="lastActive"/> ago.</summary>
    private async Task<(Data.Workspace Workspace, TestActor Owner)> SeedWorkspace(TimeSpan lastActive, bool published = false)
    {
        var workspace = TestData.Workspace(published: published);
        workspace.LastActivity = DateTimeOffset.UtcNow - lastActive;
        await Seed(workspace, TestData.Template(workspace.Id));
        var owner = await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        return (workspace, owner);
    }

    /// <summary>Runs an idle-VM cleanup the hypervisor refuses; returns the message it refused with.</summary>
    private async Task<string> FailACleanup(TestActor admin)
    {
        var (workspace, _) = await SeedWorkspace(lastActive: TimeSpan.FromHours(36));
        string message = $"refused {TestData.Short()}";
        Hypervisor.FailWhen(nameof(IHypervisorService.DeleteAll), workspace.Id, new HypervisorException(message, "host detail"));
        var response = await Client(admin).PostAsync("api/admin/janitor/idlewsvms", Body(LiveRun), Ct);
        await AssertStatus(HttpStatusCode.BadRequest, response);

        return message;
    }

    private string WriteDocument(string workspaceId)
    {
        Directory.CreateDirectory(factory.DocRoot);
        string path = Path.Combine(factory.DocRoot, $"{workspaceId}.md");
        File.WriteAllText(path, "# doc");

        return path;
    }
}
