// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

// From the Crucible API test standard (agent-docs/api-testing), adapted for TopoMojo: no MediatR, and the
// banner is printed only after the provider and the applied migrations are checked.
#nullable disable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Crucible.Api.Testing;

/// <summary>
/// What a <see cref="PostgresTestDatabase{TContext}"/> needs to know about one application.
/// </summary>
public sealed class PostgresTestDatabaseOptions<TContext> where TContext : DbContext
{
    /// <summary>
    /// The prefix of every database name: <c>{Name}_template</c> and <c>{Name}_test_N</c>. Lower case.
    /// </summary>
    public string Name { get; init; }

    /// <summary>
    /// The test assembly's name. It opens the provider banner (<see cref="PostgresTestDatabase{TContext}.Banner"/>)
    /// that CI greps for.
    /// </summary>
    public string TestAssembly { get; init; }

    /// <summary>
    /// The assembly holding the migrations, when it is not the context's own. Null when the migrations
    /// live in the context's assembly.
    /// </summary>
    public string MigrationsAssembly { get; init; }

    /// <summary>
    /// Builds a context wired the way production wires it over the provider configuration it is given.
    /// </summary>
    public Func<Action<DbContextOptionsBuilder<TContext>>, TContext> CreateContext { get; init; }
}

/// <summary>
/// Real PostgreSQL in a container, matching production: migrations are applied once to a template
/// database, and each test gets its own database created from that template.
/// </summary>
/// <remarks>
/// <para>
/// <c>CREATE DATABASE ... TEMPLATE</c> is a file-level copy, so it costs milliseconds where re-running
/// the migrations costs seconds.
/// </para>
/// <para>
/// The container starts on the first request for a session, not when the fixture is built, so a
/// contributor without Docker can still run the tests that need no database. The start is cached,
/// faulted included, so a machine without Docker gets one attempt and one clear error.
/// </para>
/// </remarks>
public sealed class PostgresTestDatabase<TContext> : IAsyncDisposable where TContext : DbContext
{
    /// <summary>The image every Crucible suite runs against, so they prove things against one server.</summary>
    public const string PostgresImage = "postgres:16-alpine";

    /// <summary>Cloning and dropping connect here, never to the database being cloned or dropped.</summary>
    private const string MaintenanceDatabase = "postgres";

    private readonly PostgresTestDatabaseOptions<TContext> _options;
    private readonly string _templateDatabase;
    private readonly Lazy<Task> _started;
    private PostgreSqlContainer _container;
    private int _databaseCount;

    public PostgresTestDatabase(PostgresTestDatabaseOptions<TContext> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.TestAssembly);
        ArgumentNullException.ThrowIfNull(options.CreateContext);

        _options = options;
        _templateDatabase = $"{options.Name}_template";
        _started = new Lazy<Task>(StartAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// The line every run prints once the template is migrated, as a console line and as an xUnit
    /// diagnostic message. CI greps for it, so a harness change cannot silently stop exercising the
    /// production database provider.
    /// </summary>
    public static string Banner(string testAssembly) =>
        $"[{testAssembly}] database provider: PostgreSQL ({PostgresImage}, real migrations)";

    /// <summary>The migrations the template database holds, for the harness's own tests.</summary>
    public string[] AppliedMigrations { get; private set; } = [];

    /// <summary>Hands out an isolated database for a single test, starting PostgreSQL on first call.</summary>
    public async Task<ITestDatabaseSession<TContext>> BeginSessionAsync()
    {
        await _started.Value;

        var databaseName = $"{_options.Name}_test_{Interlocked.Increment(ref _databaseCount)}";

        await ExecuteMaintenanceAsync($"""CREATE DATABASE "{databaseName}" TEMPLATE "{_templateDatabase}";""");

        return new Session(this, databaseName);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <remarks>
    /// No cancellation token: the one available belongs to whichever test asked first, and cancelling
    /// that test would poison the cached start for every test after it.
    /// </remarks>
    private async Task StartAsync()
    {
        try
        {
            _container = new PostgreSqlBuilder(PostgresImage).WithDatabase(_templateDatabase).Build();
            await _container.StartAsync();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not start {PostgresImage} in Docker, which these tests require. There is " +
                "deliberately no in-memory or SQLite fallback: one would report a green run that never " +
                "touched the database production uses. Start Docker and run again.",
                ex);
        }

        await using (var context = CreateContextFor(_templateDatabase))
        {
            await context.Database.MigrateAsync();

            if (!context.Database.IsNpgsql())
            {
                throw new InvalidOperationException(
                    $"The test database context runs on {context.Database.ProviderName}, not Npgsql.");
            }

            var pending = (await context.Database.GetPendingMigrationsAsync()).ToArray();

            if (pending.Length > 0)
            {
                throw new InvalidOperationException(
                    $"The template database still has pending migrations: {string.Join(", ", pending)}.");
            }

            AppliedMigrations = [.. await context.Database.GetAppliedMigrationsAsync()];

            if (AppliedMigrations.Length == 0)
            {
                throw new InvalidOperationException("No migrations were applied to the template database.");
            }
        }

        // Load-bearing. CREATE DATABASE ... TEMPLATE fails while any session is connected to the
        // template, and disposing a connection returns it to the pool rather than closing it.
        await using (var pooled = new NpgsqlConnection(ConnectionStringFor(_templateDatabase)))
        {
            NpgsqlConnection.ClearPool(pooled);
        }

        AnnounceProvider(Banner(_options.TestAssembly));
    }

    /// <summary>
    /// Sent as an xUnit diagnostic message as well as written to the console. Never set
    /// <c>diagnosticMessages</c> in <c>xunit.runner.json</c> instead: the run then hangs after the last test.
    /// </summary>
    private static void AnnounceProvider(string banner)
    {
        Console.WriteLine(banner);
        TestContext.Current?.SendDiagnosticMessage(banner);
    }

    private string ConnectionStringFor(string databaseName) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = databaseName
        }.ConnectionString;

    private TContext CreateContextFor(string databaseName) =>
        _options.CreateContext(
            builder => builder.UseNpgsql(
                ConnectionStringFor(databaseName),
                npgsql =>
                {
                    if (_options.MigrationsAssembly is not null)
                    {
                        npgsql.MigrationsAssembly(_options.MigrationsAssembly);
                    }
                }));

    private async Task ExecuteMaintenanceAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionStringFor(MaintenanceDatabase));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task DropDatabaseAsync(string databaseName)
    {
        await using (var pooled = new NpgsqlConnection(ConnectionStringFor(databaseName)))
        {
            NpgsqlConnection.ClearPool(pooled);
        }

        await ExecuteMaintenanceAsync($"""DROP DATABASE IF EXISTS "{databaseName}" WITH (FORCE);""");
    }

    private sealed class Session(PostgresTestDatabase<TContext> database, string databaseName)
        : ITestDatabaseSession<TContext>
    {
        public string DatabaseName { get; } = databaseName;

        public string ConnectionString => database.ConnectionStringFor(DatabaseName);

        public TContext CreateContext() => database.CreateContextFor(DatabaseName);

        public async ValueTask DisposeAsync() => await database.DropDatabaseAsync(DatabaseName);
    }
}
