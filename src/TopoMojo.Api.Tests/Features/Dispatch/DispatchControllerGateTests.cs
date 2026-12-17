// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Dispatches;

/// <summary>
/// Who may send, read, answer, delete and list a gamespace's dispatches. Each gate admits the gamespace's
/// managers, the gamespace agent (its grader key), and observers whose scope matches the workspace audience;
/// the near misses are a player without permissions, the agent of another gamespace, and an observer
/// holding another scope.
/// </summary>
public class DispatchControllerGateTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string Audience = "blue";

    private async Task<(Data.Workspace Workspace, Data.Gamespace Gamespace, Data.Dispatch Dispatch)> SeedDispatch(string graderKey = null)
    {
        var (workspace, gamespace) = await SeedGamespace(audience: Audience, graderKey: graderKey);
        var dispatch = TestData.Dispatch(gamespace.Id);
        await Seed(dispatch);
        return (workspace, gamespace, dispatch);
    }

    /// <summary>The key of the agent of another gamespace on <paramref name="workspace"/>.</summary>
    private async Task<string> SiblingAgentKey(Data.Workspace workspace)
    {
        string key = $"grader-{TestData.Short()}";
        await Seed(TestData.Gamespace(workspace, managerId: TestData.NewId(), graderKey: key));
        return key;
    }

    private static ChangedDispatch Answer(Data.Dispatch dispatch) => new()
    {
        Id = dispatch.Id,
        TargetName = dispatch.TargetName,
        Result = "done"
    };

    [Fact]
    public async Task Create_is_allowed_for_a_managing_player()
    {
        var (_, gamespace, _) = await SeedDispatch();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var created = await Read<Models.Dispatch>(await Client(manager).PostAsync("api/dispatch", Body(TestData.NewDispatch(gamespace.Id)), Ct));

        Assert.Equal(gamespace.Id, created.TargetGroup);
    }

    [Fact]
    public async Task Create_is_allowed_for_the_gamespace_agent()
    {
        string key = $"grader-{TestData.Short()}";
        var (_, gamespace, _) = await SeedDispatch(graderKey: key);

        var response = await ApiKeyClient(key).PostAsync("api/dispatch", Body(TestData.NewDispatch(gamespace.Id)), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Create_is_allowed_for_an_observer_whose_scope_matches_the_audience()
    {
        var (_, gamespace, _) = await SeedDispatch();
        var observer = await Actor().WithRole(UserRole.Observer).WithScope(Audience).SeedAsync(Ct);

        var response = await Client(observer).PostAsync("api/dispatch", Body(TestData.NewDispatch(gamespace.Id)), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Create_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace, _) = await SeedDispatch();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).PostAsync("api/dispatch", Body(TestData.NewDispatch(gamespace.Id)), Ct), gamespace.Id);
    }

    [Fact]
    public async Task Create_is_forbidden_for_an_observer_holding_another_scope()
    {
        var (_, gamespace, _) = await SeedDispatch();
        var observer = await Actor().WithRole(UserRole.Observer).WithScope("red").SeedAsync(Ct);

        await AssertForbidden(() => Client(observer).PostAsync("api/dispatch", Body(TestData.NewDispatch(gamespace.Id)), Ct), gamespace.Id);
    }

    [Fact]
    public async Task Create_is_forbidden_for_the_agent_of_another_gamespace()
    {
        var (workspace, gamespace, _) = await SeedDispatch();
        string key = await SiblingAgentKey(workspace);

        await AssertForbidden(() => ApiKeyClient(key).PostAsync("api/dispatch", Body(TestData.NewDispatch(gamespace.Id)), Ct), gamespace.Id);
    }

    [Fact]
    public async Task Retrieve_is_allowed_for_a_managing_player()
    {
        var (_, gamespace, dispatch) = await SeedDispatch();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var read = await Read<Models.Dispatch>(await Client(manager).GetAsync($"api/dispatch/{dispatch.Id}", Ct));

        Assert.Equal(dispatch.Id, read.Id);
    }

    [Fact]
    public async Task Retrieve_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace, dispatch) = await SeedDispatch();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).GetAsync($"api/dispatch/{dispatch.Id}", Ct), gamespace.Id);
    }

    [Fact]
    public async Task Update_is_allowed_for_the_gamespace_agent()
    {
        string key = $"grader-{TestData.Short()}";
        var (_, _, dispatch) = await SeedDispatch(graderKey: key);

        var response = await ApiKeyClient(key).PutAsync("api/dispatch", Body(Answer(dispatch)), Ct);

        await AssertStatus(HttpStatusCode.OK, response);
    }

    [Fact]
    public async Task Update_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace, dispatch) = await SeedDispatch();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).PutAsync("api/dispatch", Body(Answer(dispatch)), Ct), gamespace.Id);
    }

    [Fact]
    public async Task Update_is_forbidden_for_the_agent_of_another_gamespace()
    {
        var (workspace, gamespace, dispatch) = await SeedDispatch();
        string key = await SiblingAgentKey(workspace);

        await AssertForbidden(() => ApiKeyClient(key).PutAsync("api/dispatch", Body(Answer(dispatch)), Ct), gamespace.Id);
    }

    [Fact]
    public async Task Delete_is_allowed_for_a_managing_player()
    {
        var (_, gamespace, dispatch) = await SeedDispatch();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var response = await Client(manager).DeleteAsync($"api/dispatch/{dispatch.Id}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Null(await ReadBack(db => db.Dispatches.FindAsync([dispatch.Id], Ct).AsTask()));
    }

    [Fact]
    public async Task Delete_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace, dispatch) = await SeedDispatch();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).DeleteAsync($"api/dispatch/{dispatch.Id}", Ct), gamespace.Id);
    }

    [Fact]
    public async Task List_is_allowed_for_an_observer_whose_scope_matches_the_audience()
    {
        var (_, gamespace, dispatch) = await SeedDispatch();
        var observer = await Actor().WithRole(UserRole.Observer).WithScope(Audience).SeedAsync(Ct);

        var listed = await Read<Models.Dispatch[]>(await Client(observer).GetAsync($"api/dispatches?gs={gamespace.Id}", Ct));

        Assert.Equal(dispatch.Id, Assert.Single(listed).Id);
    }

    [Fact]
    public async Task List_is_forbidden_for_a_player_without_permissions()
    {
        var (_, gamespace, _) = await SeedDispatch();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertForbidden(() => Client(player).GetAsync($"api/dispatches?gs={gamespace.Id}", Ct), gamespace.Id);
    }

    [Fact]
    public async Task List_is_forbidden_for_an_observer_holding_another_scope()
    {
        var (_, gamespace, _) = await SeedDispatch();
        var observer = await Actor().WithRole(UserRole.Observer).WithScope("red").SeedAsync(Ct);

        await AssertForbidden(() => Client(observer).GetAsync($"api/dispatches?gs={gamespace.Id}", Ct), gamespace.Id);
    }
}
