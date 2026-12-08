// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using TopoMojo.Api.Tests.Support;
using Xunit;

// Starting a PostgreSQL container and running the migrations costs seconds, so it happens once for the
// whole assembly. The container itself starts on the first test that asks for a database, so tests that
// need none run without Docker.
[assembly: AssemblyFixture(typeof(DatabaseFixture))]

// One host for the run: everything it registers as a singleton (the claims cache, the distributed cache,
// the hub's connections, the fake hypervisor) is shared, so every test uses ids of its own.
[assembly: AssemblyFixture(typeof(TopoMojoAppFactory))]
