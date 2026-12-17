// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Threading.Tasks;
using TopoMojo.Api.Models;

namespace TopoMojo.Api.Tests.Support;

public abstract partial class ApiTestBase
{
    /// <summary>
    /// Seeds a workspace (audience <paramref name="audience"/>) and a started, active gamespace on it whose
    /// manager is a user no test signs in as, so every caller's access comes from the rows it seeds.
    /// </summary>
    protected async Task<(Data.Workspace Workspace, Data.Gamespace Gamespace)> SeedGamespace(
        string audience = null,
        bool started = true,
        bool ended = false,
        bool expired = false,
        bool allowReset = true,
        string graderKey = null,
        ChallengeSpec challenge = null)
    {
        var workspace = TestData.Workspace(audience: audience, challenge: challenge);
        var gamespace = TestData.Gamespace(
            workspace,
            managerId: TestData.NewId(),
            started: started,
            ended: ended,
            expired: expired,
            allowReset: allowReset,
            graderKey: graderKey);
        await Seed(workspace, gamespace);

        return (workspace, gamespace);
    }

    /// <summary>The gamespace row as stored, read through a cold context.</summary>
    protected Task<Data.Gamespace> StoredGamespace(string id) =>
        ReadBack(db => db.Gamespaces.FindAsync([id], Ct).AsTask());
}
