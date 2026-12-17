// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using TopoMojo.Api.Data;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// A test that needs only a database: its own PostgreSQL database, cloned from the migrated template.
/// Services are constructed by hand over <c>Db</c> or <c>NewContext()</c>.
/// </summary>
public abstract class DatabaseTestBase(DatabaseFixture fixture)
    : Crucible.Common.Testing.DatabaseTestBase<TopoMojoDbContextPostgreSQL>(fixture)
{
    protected DatabaseFixture Fixture { get; } = fixture;

    /// <summary>A caller whose user row and memberships go into this test's database.</summary>
    protected TestActorBuilder Actor() => new(Db);
}
