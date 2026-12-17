// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;
using GamespaceModel = TopoMojo.Api.Models.Gamespace;

namespace TopoMojo.Api.Tests.Features.Gamespaces;

/// <summary>
/// The gamespace list (<c>api/gamespaces</c>), the workspace preview, and gamespace favorites: who sees
/// which rows.
/// </summary>
public class GamespaceListTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string Audience = "blue";

    private static async Task<string[]> Listed(System.Net.Http.HttpClient client, string query = "") =>
        [.. (await Read<GamespaceModel[]>(await client.GetAsync($"api/gamespaces{query}", Ct))).Select(g => g.Id).Order()];

    [Fact]
    public async Task List_returns_the_gamespaces_the_caller_manages_or_plays()
    {
        var workspace = TestData.Workspace();
        string callerId = System.Guid.NewGuid().ToString();
        var managed = TestData.Gamespace(workspace, managerId: callerId);
        var played = TestData.Gamespace(workspace, managerId: TestData.NewId());
        var other = TestData.Gamespace(workspace, managerId: TestData.NewId());
        await Seed(workspace, managed, played, other);
        var caller = await Actor().WithId(callerId).PlayerOn(played.Id).SeedAsync(Ct);

        var listed = await Listed(Client(caller));

        Assert.Equal(new[] { managed.Id, played.Id }.Order(), listed);
    }

    [Fact]
    public async Task List_all_for_a_caller_who_is_not_an_observer_returns_only_its_own()
    {
        var workspace = TestData.Workspace(audience: Audience);
        var caller = await Actor().WithScope(Audience).SeedAsync(Ct);
        var mine = TestData.Gamespace(workspace, managerId: caller.Id);
        await Seed(workspace, mine, TestData.Gamespace(workspace, managerId: TestData.NewId()));

        var listed = await Listed(Client(caller), "?filter=all");

        Assert.Equal([mine.Id], listed);
    }

    [Fact]
    public async Task List_all_for_an_observer_returns_the_gamespaces_of_its_audience_only()
    {
        var blue = TestData.Workspace(audience: Audience);
        var red = TestData.Workspace(audience: "red");
        var visible = TestData.Gamespace(blue, managerId: TestData.NewId());
        await Seed(blue, red, visible, TestData.Gamespace(red, managerId: TestData.NewId()));
        var observer = await Actor().WithRole(UserRole.Observer).WithScope(Audience).SeedAsync(Ct);

        var listed = await Listed(Client(observer), "?filter=all");

        Assert.Equal([visible.Id], listed);
    }

    [Fact]
    public async Task List_all_for_an_administrator_returns_every_gamespace()
    {
        var blue = TestData.Workspace(audience: Audience);
        var red = TestData.Workspace(audience: "red");
        var first = TestData.Gamespace(blue, managerId: TestData.NewId());
        var second = TestData.Gamespace(red, managerId: TestData.NewId());
        await Seed(blue, red, first, second);
        var administrator = await Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

        var listed = await Listed(Client(administrator), "?filter=all");

        Assert.Equal(new[] { first.Id, second.Id }.Order(), listed);
    }

    [Fact]
    public async Task List_active_leaves_out_ended_and_expired_gamespaces()
    {
        var workspace = TestData.Workspace();
        var caller = await Actor().SeedAsync(Ct);
        var active = TestData.Gamespace(workspace, managerId: caller.Id);
        await Seed(
            workspace,
            active,
            TestData.Gamespace(workspace, managerId: caller.Id, ended: true),
            TestData.Gamespace(workspace, managerId: caller.Id, expired: true));

        var listed = await Listed(Client(caller), "?filter=active");

        Assert.Equal([active.Id], listed);
    }

    [Fact]
    public async Task Preview_answers_a_workspace_without_a_document_with_its_name_as_a_heading()
    {
        var workspace = TestData.Workspace(audience: "everyone");
        await Seed(workspace);
        var caller = await Actor().SeedAsync(Ct);

        var state = await Read<GameState>(await Client(caller).GetAsync($"api/preview/{workspace.Id}", Ct));

        Assert.Equal($"# {workspace.Name}", state.Markdown);
    }

    [Fact]
    public async Task Preview_refuses_a_workspace_that_does_not_exist()
    {
        var caller = await Actor().SeedAsync(Ct);

        var response = await Client(caller).GetAsync($"api/preview/{TestData.NewId()}", Ct);

        await AssertValidationProblem("wid", "ResourceNotFound", response);
    }

    [Fact]
    public async Task Favorite_stores_one_row_however_often_it_is_sent()
    {
        var (_, gamespace) = await SeedGamespace();
        var caller = await Actor().SeedAsync(Ct);
        await AssertStatus(HttpStatusCode.OK, await Client(caller).PutAsync($"api/gamespace-favorite/{gamespace.Id}", null, Ct));

        var response = await Client(caller).PutAsync($"api/gamespace-favorite/{gamespace.Id}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(1, await ReadBack(db => db.GamespaceFavorites.CountAsync(f => f.UserId == caller.Id && f.GamespaceId == gamespace.Id, Ct)));
    }

    [Fact]
    public async Task Favorite_answers_a_gamespace_that_does_not_exist_with_not_found()
    {
        var caller = await Actor().SeedAsync(Ct);

        var response = await Client(caller).PutAsync($"api/gamespace-favorite/{TestData.NewId()}", null, Ct);

        await AssertStatus(HttpStatusCode.NotFound, response);
    }

    [Fact]
    public async Task Favorites_lists_only_the_callers_own()
    {
        var (_, first) = await SeedGamespace();
        var (_, second) = await SeedGamespace();
        var caller = await Actor().SeedAsync(Ct);
        var other = await Actor().SeedAsync(Ct);
        await Seed(
            new Data.GamespaceFavorite { UserId = caller.Id, GamespaceId = first.Id },
            new Data.GamespaceFavorite { UserId = other.Id, GamespaceId = second.Id });

        var ids = await Read<string[]>(await Client(caller).GetAsync("api/gamespace-favorites", Ct));

        Assert.Equal([first.Id], ids);
    }

    [Fact]
    public async Task Unfavorite_removes_only_the_callers_row()
    {
        var (_, gamespace) = await SeedGamespace();
        var caller = await Actor().SeedAsync(Ct);
        var other = await Actor().SeedAsync(Ct);
        await Seed(
            new Data.GamespaceFavorite { UserId = caller.Id, GamespaceId = gamespace.Id },
            new Data.GamespaceFavorite { UserId = other.Id, GamespaceId = gamespace.Id });

        await AssertStatus(HttpStatusCode.OK, await Client(caller).DeleteAsync($"api/gamespace-favorite/{gamespace.Id}", Ct));

        Assert.Equal([other.Id], await ReadBack(db => db.GamespaceFavorites.Where(f => f.GamespaceId == gamespace.Id).Select(f => f.UserId).ToArrayAsync(Ct)));
    }
}
