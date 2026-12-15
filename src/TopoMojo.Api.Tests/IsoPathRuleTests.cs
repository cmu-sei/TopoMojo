// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Linq;
using Microsoft.Extensions.Logging;
using TopoMojo.Api.Extensions;
using TopoMojo.Api.Services;
using Xunit;

namespace TopoMojo.Api.Tests;

public sealed class IsoPathRuleTests
{
    private const string WorkspaceId = "11111111111111111111111111111111";
    private const string OtherId = "22222222222222222222222222222222";

    [Theory]
    [InlineData(WorkspaceId + "/tools.iso")]
    [InlineData(WorkspaceId + "/sub/tools.iso")]
    [InlineData("00000000-0000-0000-0000-000000000000/public.iso")]
    [InlineData("00000000000000000000000000000000/public.iso")]
    [InlineData("11111111-1111-1111-1111-111111111111/dashed.iso")]
    public void IsInFolder_accepts_the_folder_and_the_public_folder(string path)
    {
        Assert.True(IsoPathRule.IsInFolder(path, WorkspaceId));
    }

    [Theory]
    [InlineData(OtherId + "/answers.iso")]
    [InlineData(WorkspaceId + "/../" + OtherId + "/answers.iso")]
    [InlineData(WorkspaceId + "/ .. /answers.iso")]
    [InlineData("../" + OtherId + "/answers.iso")]
    [InlineData("[iso] " + WorkspaceId + "/tools.iso")]
    [InlineData("/" + WorkspaceId + "/tools.iso")]
    [InlineData(WorkspaceId + "\\tools.iso")]
    [InlineData("tools.iso")]
    [InlineData("")]
    [InlineData(null)]
    public void IsInFolder_refuses_other_folders_and_malformed_paths(string path)
    {
        Assert.False(IsoPathRule.IsInFolder(path, WorkspaceId));
    }

    [Theory]
    [InlineData(WorkspaceId + "/##iso##", WorkspaceId + "/b.iso")]
    [InlineData(WorkspaceId + "/##iso##", WorkspaceId + "/sub/b.iso")]
    [InlineData(WorkspaceId + "/tools-##n##.iso", WorkspaceId + "/tools-2.iso")]
    [InlineData("[iso] " + WorkspaceId + "/##iso##", "[iso] " + WorkspaceId + "/b.iso")]
    [InlineData("##folder##/tools.iso", WorkspaceId + "/tools.iso")]
    [InlineData("media/[iso] " + WorkspaceId + "/##iso##", "media/[iso] " + WorkspaceId + "/b.iso")]
    [InlineData("##folder##/tools.iso", "00000000-0000-0000-0000-000000000000/tools.iso")]
    [InlineData(WorkspaceId + "/tools.iso", WorkspaceId + "/tools.iso")]
    [InlineData(WorkspaceId + "/##iso##", "")]
    public void A_transform_that_fills_in_the_path_inside_its_folder_does_not_move_it(string raw, string expanded)
    {
        Assert.False(IsoPathRule.ExpansionMoves(raw, expanded));
    }

    /// <summary>A transform that fills in the folder itself isn't checked: only older or admin-written paths have one.</summary>
    [Theory]
    [InlineData("##folder##/tools.iso", OtherId + "/tools.iso")]
    [InlineData("##iso##", OtherId + "/answers.iso")]
    [InlineData("[iso] ##folder##/tools.iso", "[iso] " + OtherId + "/tools.iso")]
    public void A_transform_that_fills_in_the_folder_is_not_checked(string raw, string expanded)
    {
        Assert.False(IsoPathRule.ExpansionMoves(raw, expanded));
    }

    [Theory]
    [InlineData(WorkspaceId + "/##iso##", WorkspaceId + "/[iso] " + OtherId + "/answers.iso")]
    [InlineData(WorkspaceId + "/##iso##", WorkspaceId + "/..\\" + OtherId + "\\answers.iso")]
    [InlineData(WorkspaceId + "/##iso##", WorkspaceId + "/../" + OtherId + "/answers.iso")]
    [InlineData("##iso##", "/" + OtherId + "/answers.iso")]
    [InlineData("##folder##/tools.iso", "[iso] " + OtherId + "/tools.iso")]
    public void A_transform_that_moves_the_path_is_detected(string raw, string expanded)
    {
        Assert.True(IsoPathRule.ExpansionMoves(raw, expanded));
    }

    [Fact]
    public void Deploy_keeps_a_path_outside_the_folders_and_warns()
    {
        var logger = new RecordingLogger();

        string iso = TemplateService.CheckDeployIso(logger, $"{OtherId}/answers.iso", WorkspaceId, "vm", WorkspaceId);

        Assert.Equal($"{OtherId}/answers.iso", iso);
        Assert.Contains($"{OtherId}/answers.iso", Assert.Single(logger.At(LogLevel.Warning)).Message);
    }

    [Theory]
    [InlineData(WorkspaceId + "/../" + OtherId + "/answers.iso")]
    [InlineData(WorkspaceId + "\\..\\" + OtherId + "\\answers.iso")]
    [InlineData("[iso]../" + OtherId + "/answers.iso")]
    [InlineData(WorkspaceId + "/[iso] ../" + OtherId + "/answers.iso")]
    public void Deploy_drops_a_path_with_a_parent_segment_and_warns(string path)
    {
        var logger = new RecordingLogger();

        string iso = TemplateService.CheckDeployIso(logger, path, WorkspaceId, "vm", WorkspaceId);

        Assert.Equal("", iso);
        Assert.Single(logger.At(LogLevel.Warning));
    }

    [Fact]
    public void Deploy_keeps_a_path_in_the_vms_own_folder_without_a_warning()
    {
        const string gamespaceId = "33333333333333333333333333333333";
        var logger = new RecordingLogger();

        Assert.Equal($"{gamespaceId}/staged.iso", TemplateService.CheckDeployIso(logger, $"{gamespaceId}/staged.iso", WorkspaceId, "vm", gamespaceId));
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData(WorkspaceId + "/tools.iso")]
    [InlineData("00000000-0000-0000-0000-000000000000/public.iso")]
    [InlineData(WorkspaceId + "/media]../tools.iso")]
    [InlineData("")]
    public void Deploy_keeps_a_path_in_the_folders_without_a_warning(string path)
    {
        var logger = new RecordingLogger();

        Assert.Equal(path, TemplateService.CheckDeployIso(logger, path, WorkspaceId, "vm", WorkspaceId));
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }
}
