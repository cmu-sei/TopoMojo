// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Linq;
using System.Net;
using System.Threading.Tasks;
using TopoMojo.Api.Models;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Gamespaces;

/// <summary>
/// Grading, regrading, the audit trail and the progress view: what a submission stores in the gamespace's
/// challenge copy, how it scores, and when it ends the gamespace.
/// </summary>
public class GamespaceGradingTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    private const string Answer = "answer";

    private async Task<System.Net.Http.HttpResponseMessage> Submit(TestActor player, SectionSubmission submission) =>
        await Client(player).PostAsync("api/gamespace/grade", Body(submission), Ct);

    /// <summary>A one-question challenge whose history already holds <paramref name="previous"/> for section 0.</summary>
    private static ChallengeSpec WithHistory(int maxAttempts, params string[] previous)
    {
        var spec = TestData.Challenge(TestData.Question(Answer));
        spec.MaxAttempts = maxAttempts;
        spec.Submissions = [.. previous.Select(a => TestData.Submission("", 0, a))];
        return spec;
    }

    [Fact]
    public async Task Grade_scores_a_correct_answer_and_ends_the_gamespace()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var state = await Read<GameState>(await Submit(player, TestData.Submission(gamespace.Id, 0, Answer)));

        var stored = await StoredGamespace(gamespace.Id);
        var spec = TestData.StoredChallenge(stored);
        Assert.Equal((1d, 1), (spec.Score, spec.Submissions.Count));
        Assert.True(stored.HasEnded);
        Assert.Equal((100d, Answer), (state.Challenge.Score, Assert.Single(state.Challenge.Questions).Answer));
    }

    [Fact]
    public async Task Grade_stores_a_wrong_answer_and_keeps_the_gamespace_running()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Submit(player, TestData.Submission(gamespace.Id, 0, "nope")));

        var stored = await StoredGamespace(gamespace.Id);
        var spec = TestData.StoredChallenge(stored);
        Assert.Equal((0d, "nope"), (spec.Score, Assert.Single(Assert.Single(spec.Submissions).Questions).Answer));
        Assert.False(stored.HasEnded);
    }

    [Fact]
    public async Task Grade_ignores_a_repeat_of_an_earlier_submission()
    {
        var (_, gamespace) = await SeedGamespace(challenge: WithHistory(0, "nope"));
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Submit(player, TestData.Submission(gamespace.Id, 0, "nope"));

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Single(TestData.StoredChallenge(await StoredGamespace(gamespace.Id)).Submissions);
    }

    [Fact]
    public async Task Grade_ignores_an_empty_submission()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var response = await Submit(player, TestData.Submission(gamespace.Id, 0, ""));

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Empty(TestData.StoredChallenge(await StoredGamespace(gamespace.Id)).Submissions);
    }

    [Fact]
    public async Task Grade_refuses_a_submission_past_the_attempt_limit()
    {
        var (_, gamespace) = await SeedGamespace(challenge: WithHistory(1, "nope"));
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertRefused(
            HttpStatusCode.BadRequest,
            "AttemptLimitReached",
            () => Submit(player, TestData.Submission(gamespace.Id, 0, Answer)));
    }

    [Fact]
    public async Task Grade_refuses_a_submission_to_an_ended_gamespace()
    {
        var (_, gamespace) = await SeedGamespace(ended: true);
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertRefused(
            HttpStatusCode.BadRequest,
            "GamespaceIsExpired",
            () => Submit(player, TestData.Submission(gamespace.Id, 0, Answer)));
    }

    [Fact]
    public async Task Grade_refuses_a_section_the_challenge_does_not_have()
    {
        var (_, gamespace) = await SeedGamespace();
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        await AssertRefused(
            HttpStatusCode.BadRequest,
            "InvalidOperation",
            () => Submit(player, TestData.Submission(gamespace.Id, 5, Answer)));
    }

    [Fact]
    public async Task Grade_refuses_a_gamespace_that_does_not_exist()
    {
        var player = await Actor().SeedAsync(Ct);

        var response = await Submit(player, TestData.Submission(TestData.NewId(), 0, Answer));

        await AssertValidationProblem("model", "ResourceNotFound", response);
    }

    [Fact]
    public async Task Regrade_scores_earlier_submissions_against_the_workspaces_current_answers()
    {
        var workspace = TestData.Workspace(challenge: TestData.Challenge(TestData.Question("new")));
        var copy = TestData.Challenge(TestData.Question("old"));
        var earlier = TestData.Submission("", 0, "new");
        earlier.Timestamp = TestData.HoursFromNow(-1);
        copy.Submissions = [earlier];
        var gamespace = TestData.Gamespace(workspace, managerId: TestData.NewId(), challenge: copy);
        await Seed(workspace, gamespace);
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        await AssertStatus(HttpStatusCode.OK, await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/regrade", null, Ct));

        var stored = await StoredGamespace(gamespace.Id);
        var spec = TestData.StoredChallenge(stored);
        Assert.Equal((1d, "new"), (spec.Score, Assert.Single(Assert.Single(spec.Challenge.Sections).Questions).Answer));
        Assert.Equal(earlier.Timestamp, stored.EndTime);
    }

    [Fact]
    public async Task Audit_returns_the_stored_submissions()
    {
        var (_, gamespace) = await SeedGamespace(challenge: WithHistory(0, "one", "two"));
        var manager = await Actor().PlayerOn(gamespace.Id, TopoMojo.Permission.Manager).SeedAsync(Ct);

        var submissions = await Read<SectionSubmission[]>(await Client(manager).PostAsync($"api/gamespace/{gamespace.Id}/audit", null, Ct));

        Assert.Equal(["one", "two"], submissions.Select(s => s.Questions.Single().Answer));
    }

    [Fact]
    public async Task Progress_reports_attempts_points_and_the_eligible_sections()
    {
        var (_, gamespace) = await SeedGamespace(challenge: WithHistory(4, "nope"));
        var player = await Actor().PlayerOn(gamespace.Id).SeedAsync(Ct);

        var progress = await Read<ChallengeProgressView>(await Client(player).GetAsync($"api/gamespace/{gamespace.Id}/challenge/progress", Ct));

        Assert.Equal((1, 4, 100, 0d), (progress.Attempts, progress.MaxAttempts, progress.MaxPoints, progress.Score));
        Assert.Equal(1, progress.Variant.TotalSectionCount);
        Assert.Null(Assert.Single(Assert.Single(progress.Variant.Sections).Questions).Answer);
    }
}
