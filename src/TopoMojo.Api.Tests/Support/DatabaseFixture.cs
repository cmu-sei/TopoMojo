// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Data;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// Owns the PostgreSQL database for the whole test run: starts it on first use and hands out an isolated
/// session per test.
/// </summary>
/// <remarks>
/// The application injects <see cref="TopoMojoDbContext"/>, and the PostgreSQL migrations belong to its
/// <see cref="TopoMojoDbContextPostgreSQL"/> subclass, in the API's own assembly: production's
/// <c>AddTopoMojoData</c> registers exactly that pair for the <c>PostgreSQL</c> provider.
/// </remarks>
public sealed class DatabaseFixture : IAsyncLifetime, ITestDatabaseSessionSource<TopoMojoDbContextPostgreSQL>
{
    public const string TestAssembly = "TopoMojo.Api.Tests";

    private readonly PostgresTestDatabase<TopoMojoDbContextPostgreSQL> _database = new(new()
    {
        Name = "topomojo",
        TestAssembly = TestAssembly,
        CreateContext = CreateContext
    });

    /// <summary>The migrations applied to the template database every test database is cloned from.</summary>
    public System.Collections.Generic.IReadOnlyList<string> AppliedMigrations => _database.AppliedMigrations;

    /// <summary>Nothing to do here: the container starts on the first request for a session.</summary>
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public Task<ITestDatabaseSession<TopoMojoDbContextPostgreSQL>> BeginSessionAsync() => _database.BeginSessionAsync();

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    private static TopoMojoDbContextPostgreSQL CreateContext(
        Action<DbContextOptionsBuilder<TopoMojoDbContextPostgreSQL>> configureProvider,
        IServiceProvider services)
    {
        var builder = new DbContextOptionsBuilder<TopoMojoDbContextPostgreSQL>();
        configureProvider(builder);

        return new TopoMojoDbContextPostgreSQL(builder.Options);
    }
}
