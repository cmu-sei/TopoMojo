// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Workspaces;

/// <summary>
/// A caller's workspace favorites: any authenticated caller keeps its own, and only its own. The rows read
/// and written are keyed by the caller's id, which is the gate (W18).
/// </summary>
public class WorkspaceFavoritesControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private async Task<Data.Workspace> SeedWorkspace()
    {
        var workspace = TestData.Workspace();
        await Seed(workspace);
        return workspace;
    }

    private Task<string[]> FavoritesOf(string userId) =>
        ReadBack(db => db.WorkspaceFavorites.Where(f => f.UserId == userId).Select(f => f.WorkspaceId).ToArrayAsync(Ct));

    [Fact]
    public async Task Favorite_stores_a_row_for_the_caller()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(caller).PutAsync($"api/workspace-favorite/{workspace.Id}", null, Ct));

        Assert.Equal([workspace.Id], await FavoritesOf(caller.Id));
    }

    [Fact]
    public async Task Favorite_of_a_workspace_the_caller_cannot_see_is_stored()
    {
        var workspace = TestData.Workspace(audience: "red");
        await Seed(workspace);
        var caller = await Actor().WithScope("blue").SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(caller).PutAsync($"api/workspace-favorite/{workspace.Id}", null, Ct));

        Assert.Equal([workspace.Id], await FavoritesOf(caller.Id));
    }

    [Fact]
    public async Task Favorite_of_a_favorite_stores_no_second_row()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        await Seed(new Data.WorkspaceFavorite { UserId = caller.Id, WorkspaceId = workspace.Id });

        await AssertRefused(HttpStatusCode.OK, null, () => Client(caller).PutAsync($"api/workspace-favorite/{workspace.Id}", null, Ct));
    }

    [Fact]
    public async Task Favorite_of_a_missing_workspace_is_not_found()
    {
        var caller = await Actor().SeedAsync(Ct);

        await AssertRefused(HttpStatusCode.NotFound, null, () => Client(caller).PutAsync($"api/workspace-favorite/{TestData.NewId()}", null, Ct));
    }

    [Fact]
    public async Task List_returns_only_the_callers_favorites()
    {
        var mine = await SeedWorkspace();
        var theirs = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        var other = await Actor().SeedAsync(Ct);
        await Seed(
            new Data.WorkspaceFavorite { UserId = caller.Id, WorkspaceId = mine.Id },
            new Data.WorkspaceFavorite { UserId = other.Id, WorkspaceId = theirs.Id });

        var ids = await Read<string[]>(await Client(caller).GetAsync("api/workspace-favorites", Ct));

        Assert.Equal([mine.Id], ids);
    }

    [Fact]
    public async Task Unfavorite_removes_the_callers_row()
    {
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        await Seed(new Data.WorkspaceFavorite { UserId = caller.Id, WorkspaceId = workspace.Id });

        await AssertStatus(HttpStatusCode.OK, await Client(caller).DeleteAsync($"api/workspace-favorite/{workspace.Id}", Ct));

        Assert.Empty(await FavoritesOf(caller.Id));
    }

    [Fact]
    public async Task Unfavorite_leaves_another_users_favorite_of_the_same_workspace()
    {
        // Data-row gate: the other user's favorite row, keyed by its user id, is what the caller does not own.
        var workspace = await SeedWorkspace();
        var caller = await Actor().SeedAsync(Ct);
        var other = await Actor().SeedAsync(Ct);
        await Seed(new Data.WorkspaceFavorite { UserId = other.Id, WorkspaceId = workspace.Id });

        await AssertRefused(HttpStatusCode.OK, null, () => Client(caller).DeleteAsync($"api/workspace-favorite/{workspace.Id}", Ct));
    }
}
