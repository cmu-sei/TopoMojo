// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

// From the Crucible API test standard (agent-docs/api-testing), adapted for TopoMojo: the application
// injects a base context type (TopoMojoDbContext) whose PostgreSQL subclass owns the migrations, so the
// registration names both.
#nullable disable

using System;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Crucible.Api.Testing;

/// <summary>
/// Routes a request to the database of the test that made it.
/// </summary>
/// <remarks>
/// Each test registers its session under an id and sends that id as <see cref="HeaderName"/> on every
/// request. A header rather than an <c>AsyncLocal</c>: a lookup that misses then fails loudly and names
/// the request it could not route, where an ambient value that did not flow would silently resolve
/// another test's database.
/// </remarks>
internal static class TestDatabaseScope
{
    public const string HeaderName = "X-Test-Session";

    private static readonly ConcurrentDictionary<Guid, object> _sessions = new();

    public static void Register<TContext>(Guid id, ITestDatabaseSession<TContext> session)
        where TContext : DbContext => _sessions[id] = session;

    public static void Release(Guid id) => _sessions.TryRemove(id, out _);

    /// <summary>
    /// Replaces the application's registration of <typeparamref name="TService"/> (and of its
    /// implementation type <typeparamref name="TContext"/>) with one that resolves the database of the
    /// test that sent the request. Call it from <c>ConfigureTestServices</c>.
    /// </summary>
    /// <remarks>
    /// Whatever provider or connection string any configuration source holds, the application's own
    /// registration is discarded before anything resolves it, so no request can reach a database the
    /// test does not own.
    /// </remarks>
    public static void ReplaceRegistration<TService, TContext>(IServiceCollection services)
        where TService : DbContext
        where TContext : TService
    {
        services.RemoveAll<TService>();
        services.RemoveAll<TContext>();
        services.RemoveAll<DbContextOptions<TContext>>();
        services.RemoveAll<DbContextOptions>();
        services.RemoveAll<IDbContextFactory<TService>>();
        services.RemoveAll<IDbContextFactory<TContext>>();

        services.AddScoped<TService>(provider => Resolve<TContext>(
                provider.GetRequiredService<IHttpContextAccessor>().HttpContext)
            .CreateContext());
        services.AddScoped<TContext>(provider => (TContext)provider.GetRequiredService<TService>());
    }

    /// <summary>The session belonging to the test that made <paramref name="context"/>'s request.</summary>
    public static ITestDatabaseSession<TContext> Resolve<TContext>(HttpContext context) where TContext : DbContext
    {
        if (context is null)
        {
            throw new InvalidOperationException(
                $"A {typeof(TContext).Name} was resolved outside a request, where no {HeaderName} header " +
                "can say which test database to use. Resolve one from a request scope, or take a context " +
                "from DatabaseTestBase.NewContext.");
        }

        var value = context.Request.Headers[HeaderName].ToString();

        if (!Guid.TryParse(value, out var id))
        {
            throw new InvalidOperationException(
                $"{context.Request.Method} {context.Request.Path} carries no usable {HeaderName} " +
                $"header (found '{value}'). Send requests with a client from ApiTestBase, which sets it.");
        }

        if (!_sessions.TryGetValue(id, out var session))
        {
            throw new InvalidOperationException(
                $"{HeaderName} '{id}' names no registered test database, so the test that owns it has " +
                "already torn down. A request outlived the test that made it; await it before the test " +
                "returns.");
        }

        return (ITestDatabaseSession<TContext>)session;
    }
}
