// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Dispatches;

/// <summary>
/// Dispatches: commands a gamespace's manager sends to the agent in its VMs, and the answers the agent
/// stores. What each request stores, and how a targeted and a broadcast dispatch take answers.
/// </summary>
public class DispatchControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private async Task<(Data.Gamespace Gamespace, TestActor Manager)> SeedManagedGamespace()
    {
        var (_, gamespace) = await SeedGamespace();
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);
        return (gamespace, manager);
    }

    private Task<Data.Dispatch[]> StoredDispatches(string gamespaceId) =>
        ReadBack(db => db.Dispatches.Where(d => d.TargetGroup == gamespaceId).ToArrayAsync(Ct));

    [Fact]
    public async Task Create_stores_the_dispatch_with_a_generated_reference()
    {
        var (gamespace, manager) = await SeedManagedGamespace();

        var created = await Read<Models.Dispatch>(await Client(manager).PostAsync("api/dispatch", Body(TestData.NewDispatch(gamespace.Id, "kali", "whoami")), Ct));

        var stored = Assert.Single(await StoredDispatches(gamespace.Id));
        Assert.Equal((created.Id, "kali", "whoami"), (stored.Id, stored.TargetName, stored.Trigger));
        Assert.Matches("^[0-9a-f]{32}$", stored.ReferenceId);
    }

    [Fact]
    public async Task Create_refuses_a_dispatch_without_a_trigger()
    {
        var (gamespace, manager) = await SeedManagedGamespace();

        var response = await Client(manager).PostAsync("api/dispatch", Body(TestData.NewDispatch(gamespace.Id, trigger: "")), Ct);

        await AssertValidationProblem("model", "InvalidPropertyValue 'trigger'", response);
    }

    [Fact]
    public async Task Create_refuses_a_target_group_that_is_not_a_gamespace()
    {
        var (_, manager) = await SeedManagedGamespace();

        var response = await Client(manager).PostAsync("api/dispatch", Body(TestData.NewDispatch(TestData.NewId())), Ct);

        await AssertValidationProblem("model", "ResourceNotFound", response);
    }

    [Fact]
    public async Task Update_stores_the_answer_of_the_targeted_vm()
    {
        var (gamespace, manager) = await SeedManagedGamespace();
        var dispatch = TestData.Dispatch(gamespace.Id);
        await Seed(dispatch);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).PutAsync("api/dispatch", Body(new ChangedDispatch { Id = dispatch.Id, TargetName = dispatch.TargetName, Result = "root", Error = "" }), Ct));

        var stored = Assert.Single(await StoredDispatches(gamespace.Id));
        Assert.Equal(("root", dispatch.Trigger), (stored.Result, stored.Trigger));
        Assert.True(stored.WhenUpdated > dispatch.WhenUpdated);
    }

    [Fact]
    public async Task Update_refuses_an_answer_from_another_vm()
    {
        var (gamespace, manager) = await SeedManagedGamespace();
        var dispatch = TestData.Dispatch(gamespace.Id);
        await Seed(dispatch);

        await AssertRefused(
            HttpStatusCode.BadRequest,
            "ActionForbidden",
            () => Client(manager).PutAsync("api/dispatch", Body(new ChangedDispatch { Id = dispatch.Id, TargetName = "other", Result = "root" }), Ct),
            gamespace.Id);
    }

    [Fact]
    public async Task Update_of_a_broadcast_stores_each_answer_as_a_copy()
    {
        var (gamespace, manager) = await SeedManagedGamespace();
        var dispatch = TestData.Dispatch(gamespace.Id);
        dispatch.TargetName = "";
        await Seed(dispatch);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).PutAsync("api/dispatch", Body(new ChangedDispatch { Id = dispatch.Id, TargetName = "kali", Result = "root" }), Ct));

        var stored = await StoredDispatches(gamespace.Id);
        Assert.Equal(
            [("", null, dispatch.Trigger), ("kali", "root", dispatch.Trigger)],
            stored.OrderBy(d => d.TargetName).Select(d => (d.TargetName, d.Result, d.Trigger)));
    }

    /// <summary>The update body has no target group, so an answer cannot move a dispatch to another gamespace.</summary>
    [Fact]
    public async Task Update_keeps_the_target_group_whatever_the_body_says()
    {
        var (gamespace, manager) = await SeedManagedGamespace();
        var (_, elsewhere) = await SeedGamespace();
        var dispatch = TestData.Dispatch(gamespace.Id);
        await Seed(dispatch);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).PutAsync(
            "api/dispatch",
            Body(new { id = dispatch.Id, targetName = dispatch.TargetName, result = "root", targetGroup = elsewhere.Id }),
            Ct));

        var stored = await ReadBack(db => db.Dispatches.SingleAsync(d => d.Id == dispatch.Id, Ct));
        Assert.Equal(("root", gamespace.Id), (stored.Result, stored.TargetGroup));
    }

    [Fact]
    public async Task Delete_removes_only_that_dispatch()
    {
        var (gamespace, manager) = await SeedManagedGamespace();
        var deleted = TestData.Dispatch(gamespace.Id);
        var kept = TestData.Dispatch(gamespace.Id);
        await Seed(deleted, kept);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).DeleteAsync($"api/dispatch/{deleted.Id}", Ct));

        Assert.Equal([kept.Id], (await StoredDispatches(gamespace.Id)).Select(d => d.Id));
    }

    [Fact]
    public async Task List_returns_the_gamespaces_dispatches_oldest_first()
    {
        var (gamespace, manager) = await SeedManagedGamespace();
        var (_, other) = await SeedGamespace();
        var older = TestData.Dispatch(gamespace.Id);
        older.WhenCreated = DateTimeOffset.UtcNow.AddMinutes(-5);
        var newer = TestData.Dispatch(gamespace.Id);
        await Seed(newer, older, TestData.Dispatch(other.Id));

        var listed = await Read<Models.Dispatch[]>(await Client(manager).GetAsync($"api/dispatches?gs={gamespace.Id}", Ct));

        Assert.Equal([older.Id, newer.Id], listed.Select(d => d.Id));
    }

    [Fact]
    public async Task List_pending_returns_only_unanswered_dispatches()
    {
        var (gamespace, manager) = await SeedManagedGamespace();
        var pending = TestData.Dispatch(gamespace.Id);
        pending.WhenUpdated = DateTimeOffset.MinValue;
        await Seed(pending, TestData.Dispatch(gamespace.Id));

        var listed = await Read<Models.Dispatch[]>(await Client(manager).GetAsync($"api/dispatches?gs={gamespace.Id}&filter=pending", Ct));

        Assert.Equal([pending.Id], listed.Select(d => d.Id));
    }

    [Fact]
    public async Task List_refuses_a_gamespace_that_does_not_exist()
    {
        var (_, manager) = await SeedManagedGamespace();

        var response = await Client(manager).GetAsync($"api/dispatches?gs={TestData.NewId()}", Ct);

        await AssertValidationProblem("model", "ResourceNotFound", response);
    }
}
