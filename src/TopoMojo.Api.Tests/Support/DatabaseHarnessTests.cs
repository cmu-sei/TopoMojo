// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TopoMojo.Api.Data;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

public class DatabaseHarnessTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    /// <summary>
    /// A value of a uniquely indexed column (<c>Users.ServiceAccountClientId</c>): if the two
    /// <c>Duplicates_*</c> tests shared a database, whichever ran second would fail.
    /// </summary>
    private const string SharedKey = "isolation-probe";

    [Fact]
    public async Task Saved_entities_survive_a_new_context()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);

        var stored = await ReadBack(db => db.Workspaces.SingleOrDefaultAsync(x => x.Id == workspace.Id, Ct));

        Assert.NotNull(stored);
    }

    [Fact]
    public async Task Duplicates_across_tests_are_isolated_first()
    {
        await Actor().AsServiceAccount(SharedKey).SeedAsync(Ct);

        Assert.Equal(1, await Db.Users.CountAsync(x => x.ServiceAccountClientId == SharedKey, Ct));
    }

    [Fact]
    public async Task Duplicates_across_tests_are_isolated_second()
    {
        await Actor().AsServiceAccount(SharedKey).SeedAsync(Ct);

        Assert.Equal(1, await Db.Users.CountAsync(x => x.ServiceAccountClientId == SharedKey, Ct));
    }

    /// <summary>
    /// The probes above are an isolation check only because the database refuses a second row with the
    /// same key; this proves the unique index is in force.
    /// </summary>
    [Fact]
    public async Task A_second_row_with_the_isolation_key_is_refused()
    {
        await Actor().AsServiceAccount(SharedKey).SeedAsync(Ct);
        await using var context = NewContext();

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => new TestActorBuilder(context).AsServiceAccount(SharedKey).SeedAsync(Ct));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public void Uses_the_real_postgres_provider()
    {
        Assert.True(Db.Database.IsNpgsql());
    }

    /// <summary>EnsureCreated leaves no history, so this proves the template was built by the migrations.</summary>
    [Fact]
    public async Task Applies_the_real_migration_history()
    {
        var applied = await Db.Database.GetAppliedMigrationsAsync(Ct);

        Assert.Equal(Fixture.AppliedMigrations, applied);
        Assert.Empty(await Db.Database.GetPendingMigrationsAsync(Ct));
    }

    /// <summary>The cascade a workspace delete relies on: its templates and workers go with it.</summary>
    [Fact]
    public async Task Deleting_a_workspace_cascades_to_its_templates_and_workers()
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id);
        await Seed(workspace, template);
        await Actor().WorkerOn(workspace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        await using (var context = NewContext())
        {
            context.Workspaces.Remove(await context.Workspaces.SingleAsync(w => w.Id == workspace.Id, Ct));
            await context.SaveChangesAsync(Ct);
        }

        await using var cold = NewContext();
        Assert.False(await cold.Templates.AnyAsync(t => t.Id == template.Id, Ct));
        Assert.False(await cold.Workers.AnyAsync(w => w.WorkspaceId == workspace.Id, Ct));
    }
}
