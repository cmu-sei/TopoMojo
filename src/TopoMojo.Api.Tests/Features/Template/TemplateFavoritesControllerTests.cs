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

namespace TopoMojo.Api.Tests.Features.Templates;

/// <summary>
/// Template favorites are an administrator's list: each route checks <c>Actor.IsAdmin</c> inline, so a
/// creator, the next role down, is the near miss.
/// </summary>
public class TemplateFavoritesControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private Task<TestActor> Admin() => Actor().WithRole(UserRole.Administrator).SeedAsync(Ct);

    private Task<TestActor> Creator() => Actor().WithRole(UserRole.Creator).SeedAsync(Ct);

    private Task<string[]> StoredFavorites(TestActor actor) =>
        ReadBack(db => db.TemplateFavorites.Where(f => f.UserId == actor.Id).Select(f => f.TemplateId).ToArrayAsync(Ct));

    [Fact]
    public async Task List_returns_only_the_administrators_own_favorites()
    {
        var (_, mine) = await SeedWorkspaceTemplate();
        var (_, theirs) = await SeedWorkspaceTemplate();
        var admin = await Admin();
        var other = await Admin();
        await Seed(TestData.TemplateFavorite(admin.Id, mine.Id), TestData.TemplateFavorite(other.Id, theirs.Id));

        var ids = await Read<string[]>(await Client(admin).GetAsync("api/template-favorites", Ct));

        Assert.Equal([mine.Id], ids);
    }

    [Fact]
    public async Task List_is_forbidden_to_a_creator_holding_a_favorite()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var creator = await Creator();
        await Seed(TestData.TemplateFavorite(creator.Id, template.Id));

        await AssertForbidden(() => Client(creator).GetAsync("api/template-favorites", Ct));
    }

    [Fact]
    public async Task Favorite_is_stored_for_an_administrator()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Admin();

        var response = await Client(admin).PutAsync($"api/template-favorite/{template.Id}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal([template.Id], await StoredFavorites(admin));
    }

    [Fact]
    public async Task Favorite_is_forbidden_to_a_creator()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var creator = await Creator();

        await AssertForbidden(() => Client(creator).PutAsync($"api/template-favorite/{template.Id}", null, Ct));
    }

    [Fact]
    public async Task Favorite_of_a_template_already_favorited_keeps_one_row()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Admin();
        await Seed(TestData.TemplateFavorite(admin.Id, template.Id));

        var response = await Client(admin).PutAsync($"api/template-favorite/{template.Id}", null, Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal([template.Id], await StoredFavorites(admin));
    }

    [Fact]
    public async Task Favorite_of_a_missing_template_is_not_found()
    {
        var admin = await Admin();

        var response = await Client(admin).PutAsync($"api/template-favorite/{TestData.NewId()}", null, Ct);

        await AssertStatus(HttpStatusCode.NotFound, response);
        Assert.Empty(await StoredFavorites(admin));
    }

    [Fact]
    public async Task Unfavorite_removes_the_administrators_favorite()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Admin();
        await Seed(TestData.TemplateFavorite(admin.Id, template.Id));

        var response = await Client(admin).DeleteAsync($"api/template-favorite/{template.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Empty(await StoredFavorites(admin));
    }

    [Fact]
    public async Task Unfavorite_is_forbidden_to_a_creator_holding_the_favorite()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var creator = await Creator();
        await Seed(TestData.TemplateFavorite(creator.Id, template.Id));

        await AssertForbidden(() => Client(creator).DeleteAsync($"api/template-favorite/{template.Id}", Ct));
    }

    [Fact]
    public async Task Unfavorite_of_a_template_never_favorited_is_answered_ok()
    {
        var (_, template) = await SeedWorkspaceTemplate();
        var admin = await Admin();

        string before = await DatabaseDigest();

        var response = await Client(admin).DeleteAsync($"api/template-favorite/{template.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(before, await DatabaseDigest());
    }
}
