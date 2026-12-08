// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

// From the Crucible API test standard (agent-docs/api-testing), adapted for TopoMojo: no MediatR, since
// TopoMojo publishes no entity events.
#nullable disable

using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Crucible.Api.Testing;

/// <summary>
/// Hands out an isolated database per test. The application's <c>DatabaseFixture</c> implements this,
/// which is what <see cref="DatabaseTestBase{TContext}"/> and <see cref="ApiTestBase{TContext}"/> ask.
/// </summary>
public interface ITestDatabaseSessionSource<TContext> where TContext : DbContext
{
    /// <summary>Creates a database no other test can see, cloned from the migrated template.</summary>
    Task<ITestDatabaseSession<TContext>> BeginSessionAsync();
}

/// <summary>
/// One test's isolated database. Disposing it drops the database.
/// </summary>
/// <remarks>
/// Each test gets its own PostgreSQL database rather than a rolled-back transaction, so
/// <c>SaveChanges</c>, cascades and unique indexes behave exactly as in production.
/// </remarks>
public interface ITestDatabaseSession<TContext> : IAsyncDisposable where TContext : DbContext
{
    /// <summary>The name of this session's database, for the harness's own tests.</summary>
    string DatabaseName { get; }

    /// <summary>
    /// This session's database as a connection string, for handing to configuration rather than to a
    /// context.
    /// </summary>
    string ConnectionString { get; }

    /// <summary>
    /// Creates a new context over this session's database. Call more than once when a test needs to
    /// re-read through a cold change tracker. The caller owns it.
    /// </summary>
    TContext CreateContext();
}
