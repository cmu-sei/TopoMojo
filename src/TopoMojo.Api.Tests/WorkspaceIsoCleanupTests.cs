// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using TopoMojo.Api.Data;
using TopoMojo.Api.Services;
using TopoMojo.Api.Tests.Support;
using TopoMojo.Hypervisor;
using Xunit;

namespace TopoMojo.Api.Tests;

public sealed class WorkspaceIsoCleanupTests(DatabaseFixture database) : DatabaseTestBase(database)
{
    private static readonly string Public = IsoHypervisor.PublicBin;

    private static string NewId() => Guid.NewGuid().ToString("n");

    private static WorkspaceIsoService IsoService(DocRootFixture fixture, IHypervisorService pod, FileUploadOptions options = null) => new(
        NullLogger<WorkspaceIsoService>.Instance,
        pod,
        options ?? new FileUploadOptions { UseDatastoreApi = true },
        new TemplateStore(fixture.Db),
        new GamespaceStore(fixture.Db)
    );

    /// <summary>A template in a workspace that points at an ISO, the way Link (then Unlink) leaves one.</summary>
    private static async Task AddTemplate(DocRootFixture fixture, string workspaceId, string iso)
    {
        fixture.Db.Templates.Add(new Data.Template
        {
            Id = NewId(),
            Name = "unlinked",
            WorkspaceId = workspaceId,
            Iso = iso
        });
        await fixture.Db.SaveChangesAsync();
    }

    private static WorkspaceService Workspaces(DocRootFixture fixture, WorkspaceIsoService isos) => new(
        fixture.Store,
        null,
        NullHypervisor.Create(),
        new MemoryCache(new MemoryCacheOptions()),
        NullLogger<WorkspaceService>.Instance,
        DocRootFixture.Mapper,
        new CoreOptions { DocPath = fixture.Root },
        isos
    );

    private static JanitorService Janitor(DocRootFixture fixture, WorkspaceIsoService isos, string tenant = "") => new(
        NullLogger<JanitorService>.Instance,
        new CoreOptions { DocPath = fixture.Root, Tenant = tenant },
        NullHypervisor.Create(),
        fixture.Store,
        null,
        new FileUploadOptions { DocRoot = fixture.Root },
        isos
    );

    private static readonly JanitorOptions Live = new() { DryRun = false };

    [Fact]
    public async Task DeletingAWorkspaceRemovesItsIsosOnly()
    {
        using var fixture = new DocRootFixture(NewContext());
        string id = await fixture.AddWorkspace();
        string other = await fixture.AddWorkspace();
        var (pod, state) = IsoHypervisor.Create(
            $"{id}/a.iso", $"{id}/b.iso", $"{other}/c.iso", $"{Public}/shared.iso");

        await Workspaces(fixture, IsoService(fixture, pod)).Delete(id);

        Assert.Equal([$"iso/{id}/a.iso", $"iso/{id}/b.iso"], state.Deleted.Order(StringComparer.Ordinal));
        Assert.Equal([$"{Public}/shared.iso", $"{other}/c.iso"], state.Isos.Order(StringComparer.Ordinal));
        Assert.Null(await fixture.Store.Retrieve(id));
    }

    [Fact]
    public async Task OneIsoFailingToDeleteDoesNotStopTheRestOrFailTheDelete()
    {
        using var fixture = new DocRootFixture(NewContext());
        string id = await fixture.AddWorkspace();
        var (pod, state) = IsoHypervisor.Create($"{id}/a.iso", $"{id}/b.iso");
        state.FailOn = "a.iso";

        await Workspaces(fixture, IsoService(fixture, pod)).Delete(id);

        Assert.Equal([$"iso/{id}/b.iso"], state.Deleted);
        Assert.Null(await fixture.Store.Retrieve(id));
    }

    [Fact]
    public async Task DeletingAWorkspaceRemovesItsLocalIsoFiles()
    {
        using var fixture = new DocRootFixture(NewContext());
        string id = await fixture.AddWorkspace();
        string other = await fixture.AddWorkspace();
        string isoRoot = Path.Combine(Path.GetDirectoryName(fixture.Root), "isos");
        Directory.CreateDirectory(Path.Combine(isoRoot, id));
        Directory.CreateDirectory(Path.Combine(isoRoot, other));
        File.WriteAllText(Path.Combine(isoRoot, id, "a.iso"), "iso");
        File.WriteAllText(Path.Combine(isoRoot, other, "c.iso"), "iso");
        var (pod, _) = IsoHypervisor.Create($"{id}/a.iso", $"{other}/c.iso");

        await Workspaces(fixture, IsoService(fixture, pod, new FileUploadOptions { IsoRoot = isoRoot })).Delete(id);

        Assert.False(File.Exists(Path.Combine(isoRoot, id, "a.iso")));
        Assert.True(File.Exists(Path.Combine(isoRoot, other, "c.iso")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("not-a-guid")]
    public async Task DeleteAllIgnoresAnIdThatIsNotAWorkspaceScope(string id)
    {
        using var fixture = new DocRootFixture(NewContext());
        var (pod, state) = IsoHypervisor.Create($"{Public}/shared.iso");

        Assert.Empty(await IsoService(fixture, pod).DeleteAll(id));
        Assert.Empty(state.Deleted);
    }

    [Fact]
    public async Task DeleteAllNeverTouchesThePublicBin()
    {
        using var fixture = new DocRootFixture(NewContext());
        var (pod, state) = IsoHypervisor.Create($"{Public}/shared.iso");

        Assert.Empty(await IsoService(fixture, pod).DeleteAll(Public));
        Assert.Empty(state.Deleted);
    }

    [Fact]
    public async Task SweepRemovesTheIsosOfAWorkspaceThatNoLongerExists()
    {
        using var fixture = new DocRootFixture(NewContext());
        string live = await fixture.AddWorkspace();
        string orphan = NewId();
        var (pod, state) = IsoHypervisor.Create(
            $"{orphan}/a.iso", $"{orphan}/b.iso", $"{live}/c.iso", $"{Public}/shared.iso");

        var reports = await Janitor(fixture, IsoService(fixture, pod)).CleanupOrphanedIsos(Live);

        Assert.Equal([$"iso/{orphan}/a.iso", $"iso/{orphan}/b.iso"], state.Deleted.Order(StringComparer.Ordinal));
        var report = Assert.Single(reports);
        Assert.Equal("OrphanedIso", report.Reason);
        Assert.Equal(orphan, report.Id);
        Assert.Equal("a.iso, b.iso", report.Name);
    }

    [Fact]
    public async Task SweepDryRunReportsWithoutDeleting()
    {
        using var fixture = new DocRootFixture(NewContext());
        await fixture.AddWorkspace();
        string orphan = NewId();
        var (pod, state) = IsoHypervisor.Create($"{orphan}/a.iso");

        var reports = await Janitor(fixture, IsoService(fixture, pod)).CleanupOrphanedIsos(new JanitorOptions { DryRun = true });

        Assert.Equal(orphan, Assert.Single(reports).Id);
        Assert.Empty(state.Deleted);
    }

    [Fact]
    public async Task SweepLeavesIsosOfOtherTenantsAndNonWorkspaceFolders()
    {
        using var fixture = new DocRootFixture(NewContext());
        await fixture.AddWorkspace("tm" + NewId()[2..]);
        string mine = "tm" + NewId()[2..];
        string theirs = "ab" + NewId()[2..];
        var (pod, state) = IsoHypervisor.Create(
            $"{mine}/a.iso", $"{theirs}/b.iso", "readme/c.iso", $"{Guid.NewGuid()}/d.iso");

        var reports = await Janitor(fixture, IsoService(fixture, pod), "tm").CleanupOrphanedIsos(Live);

        Assert.Equal(mine, Assert.Single(reports).Id);
        Assert.Equal([$"iso/{mine}/a.iso"], state.Deleted);
    }

    [Fact]
    public async Task SweepDeletesNothingWhenThereAreNoWorkspacesAtAll()
    {
        using var fixture = new DocRootFixture(NewContext());
        string orphan = NewId();
        var (pod, state) = IsoHypervisor.Create($"{orphan}/a.iso");
        var janitor = Janitor(fixture, IsoService(fixture, pod));

        Assert.Empty(await janitor.CleanupOrphanedIsos(Live));
        Assert.Empty(state.Deleted);

        // A dry run still shows what is there.
        var dry = await janitor.CleanupOrphanedIsos(new JanitorOptions { DryRun = true });
        Assert.Equal(orphan, Assert.Single(dry).Id);
        Assert.Empty(state.Deleted);
    }

    [Fact]
    public async Task SweepSurvivesTheIsoStoreFailingToList()
    {
        using var fixture = new DocRootFixture(NewContext());
        await fixture.AddWorkspace();
        var (pod, state) = IsoHypervisor.Create($"{NewId()}/a.iso");
        state.FailList = true;

        Assert.Empty(await Janitor(fixture, IsoService(fixture, pod)).CleanupOrphanedIsos(Live));
        Assert.Empty(state.Deleted);
    }

    [Fact]
    public async Task SweepRemovesLocalIsoFilesOfAWorkspaceThatNoLongerExists()
    {
        using var fixture = new DocRootFixture(NewContext());
        string live = await fixture.AddWorkspace();
        string orphan = NewId();
        string isoRoot = Path.Combine(Path.GetDirectoryName(fixture.Root), "isos");
        foreach (string id in new[] { live, orphan })
        {
            Directory.CreateDirectory(Path.Combine(isoRoot, id));
            File.WriteAllText(Path.Combine(isoRoot, id, "a.iso"), "iso");
        }
        var (pod, _) = IsoHypervisor.Create($"{live}/a.iso", $"{orphan}/a.iso");

        var reports = await Janitor(fixture, IsoService(fixture, pod, new FileUploadOptions { IsoRoot = isoRoot }))
            .CleanupOrphanedIsos(Live);

        Assert.Equal(orphan, Assert.Single(reports).Id);
        Assert.False(File.Exists(Path.Combine(isoRoot, orphan, "a.iso")));
        Assert.True(File.Exists(Path.Combine(isoRoot, live, "a.iso")));
    }

    [Fact]
    public async Task DeletingAWorkspaceWithAnUnderscoreInItsTenantPrefixRemovesItsIsos()
    {
        using var fixture = new DocRootFixture(NewContext());
        string id = await fixture.AddWorkspace("tm_" + NewId()[3..]);
        var (pod, state) = IsoHypervisor.Create($"{id}/a.iso");

        await Workspaces(fixture, IsoService(fixture, pod)).Delete(id);

        Assert.Equal([$"iso/{id}/a.iso"], state.Deleted);
    }

    [Fact]
    public async Task DeletingAWorkspaceKeepsAnIsoAnotherWorkspacesTemplateStillUses()
    {
        using var fixture = new DocRootFixture(NewContext());
        string id = await fixture.AddWorkspace();
        string other = await fixture.AddWorkspace();
        // other linked a template of id's, then unlinked it: its own copy keeps id's ISO.
        await AddTemplate(fixture, other, $"{id}/tools.iso");
        var (pod, state) = IsoHypervisor.Create($"{id}/tools.iso", $"{id}/unused.iso");

        await Workspaces(fixture, IsoService(fixture, pod)).Delete(id);

        Assert.Equal([$"iso/{id}/unused.iso"], state.Deleted);
        Assert.Contains($"{id}/tools.iso", state.Isos);
    }

    [Fact]
    public async Task DeleteKeepsAnIsoAnActiveGamespaceUses()
    {
        using var fixture = new DocRootFixture(NewContext());
        string id = await fixture.AddWorkspace();
        // The scope's own template doesn't count, so only the running gamespace keeps the ISO.
        await AddTemplate(fixture, id, $"{id}/tools.iso");
        fixture.Db.Gamespaces.Add(new Data.Gamespace
        {
            Id = NewId(),
            Name = "running",
            WorkspaceId = id,
            StartTime = DateTimeOffset.UtcNow.AddMinutes(-5),
            EndTime = DateTimeOffset.MinValue,
            ExpirationTime = DateTimeOffset.UtcNow.AddHours(1)
        });
        await fixture.Db.SaveChangesAsync(Ct);
        var (pod, state) = IsoHypervisor.Create($"{id}/tools.iso");

        Assert.Empty(await IsoService(fixture, pod).Delete(id, ["tools.iso"]));
        Assert.Empty(state.Deleted);
    }

    [Fact]
    public async Task DeleteIgnoresTheScopesOwnTemplates()
    {
        using var fixture = new DocRootFixture(NewContext());
        string id = await fixture.AddWorkspace();
        await AddTemplate(fixture, id, $"{id}/tools.iso");
        var (pod, state) = IsoHypervisor.Create($"{id}/tools.iso");

        Assert.Equal(["tools.iso"], await IsoService(fixture, pod).Delete(id, ["tools.iso"]));
        Assert.Equal([$"iso/{id}/tools.iso"], state.Deleted);
    }

    [Fact]
    public async Task SweepKeepsAnOrphanedIsoALiveWorkspacesTemplateStillUses()
    {
        using var fixture = new DocRootFixture(NewContext());
        string live = await fixture.AddWorkspace();
        string orphan = NewId();
        await AddTemplate(fixture, live, $"{orphan}/tools.iso");
        var (pod, state) = IsoHypervisor.Create($"{orphan}/tools.iso", $"{orphan}/unused.iso");
        var janitor = Janitor(fixture, IsoService(fixture, pod));

        var dry = await janitor.CleanupOrphanedIsos(new JanitorOptions { DryRun = true });
        Assert.Equal("unused.iso", Assert.Single(dry).Name);

        var reports = await janitor.CleanupOrphanedIsos(Live);
        Assert.Equal("unused.iso", Assert.Single(reports).Name);
        Assert.Equal([$"iso/{orphan}/unused.iso"], state.Deleted);
    }

    [Fact]
    public async Task DeleteKeepsAnIsoWhenItsUsageCannotBeChecked()
    {
        using var fixture = new DocRootFixture(NewContext());
        string id = await fixture.AddWorkspace();
        var (pod, state) = IsoHypervisor.Create($"{id}/tools.iso");
        var isos = new WorkspaceIsoService(
            NullLogger<WorkspaceIsoService>.Instance,
            pod,
            new FileUploadOptions { UseDatastoreApi = true },
            new TemplateStore(fixture.Db),
            null
        );

        Assert.Empty(await isos.Delete(id, ["tools.iso"]));
        Assert.Empty(state.Deleted);
    }
}
