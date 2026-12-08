// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

// From the Crucible API test standard (agent-docs/api-testing), adapted for TopoMojo: no MediatR.
#nullable disable

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Crucible.Api.Testing;

/// <summary>
/// The core of the application's <c>DatabaseTestBase</c>: each test gets its own isolated database from
/// the run-wide fixture.
/// </summary>
public abstract class DatabaseTestBase<TContext>(ITestDatabaseSessionSource<TContext> sessions) : IAsyncLifetime
    where TContext : DbContext
{
    /// <summary>
    /// The test's own database. Protected because the application's <c>ApiTestBase</c> registers it with
    /// <see cref="TestDatabaseScope"/>, which is how a request reaches it.
    /// </summary>
    protected ITestDatabaseSession<TContext> Session { get; private set; }

    /// <summary>
    /// The running test's cancellation token. Passing it to awaited calls is what lets the runner cancel
    /// a test that hangs. xUnit1051 enforces it in test methods.
    /// </summary>
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The context the test seeds with. Created once per test over a database no other test can see.</summary>
    protected TContext Db { get; private set; }

    /// <summary>
    /// Creates an additional context over the same database, for re-reading through a cold change
    /// tracker after a save. The caller owns it: scope it with <c>await using</c>.
    /// </summary>
    protected TContext NewContext() => Session.CreateContext();

    /// <summary>
    /// Runs <paramref name="query"/> on a fresh <see cref="NewContext"/> and disposes it: a cold re-read in
    /// one expression.
    /// </summary>
    protected async Task<T> ReadBack<T>(Func<TContext, Task<T>> query)
    {
        ArgumentNullException.ThrowIfNull(query);

        await using var context = NewContext();

        return await query(context);
    }

    /// <summary>Adds entities and saves. Returns nothing, so a test keeps using the references it holds.</summary>
    protected async Task Seed(params object[] entities)
    {
        Db.AddRange(entities);
        await Db.SaveChangesAsync(Ct);
    }

    /// <summary>
    /// Polls until <paramref name="condition"/> holds, or fails the test naming <paramref name="what"/>.
    /// A last resort; see <see cref="Waits.Until"/>.
    /// </summary>
    protected static Task WaitUntil(Func<Task<bool>> condition, string what) => Waits.Until(condition, what, Ct);

    public virtual async ValueTask InitializeAsync()
    {
        Session = await sessions.BeginSessionAsync();
        Db = NewContext();
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }

        if (Session is not null)
        {
            await Session.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }
}
