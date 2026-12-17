// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using TopoMojo.Api.Models;

namespace TopoMojo.Api.Tests.Support;

public static partial class TestData
{
    /// <summary>
    /// A time <paramref name="hours"/> from now in whole seconds, which survives PostgreSQL's microsecond
    /// precision unchanged, so a stored value compares equal to the one sent.
    /// </summary>
    public static System.DateTimeOffset HoursFromNow(int hours) =>
        System.DateTimeOffset.FromUnixTimeSeconds(System.DateTimeOffset.UtcNow.AddHours(hours).ToUnixTimeSeconds());

    /// <summary>A registration of <paramref name="workspaceId"/> for the caller, with no players named.</summary>
    public static GamespaceRegistration Registration(string workspaceId, params RegistrationPlayer[] players) => new()
    {
        ResourceId = workspaceId,
        Players = players
    };

    /// <summary>A player a registration names.</summary>
    public static RegistrationPlayer RegistrationPlayer(string subjectId, string name = "Named Player") => new()
    {
        SubjectId = subjectId,
        SubjectName = name
    };

    /// <summary>A submission of <paramref name="answers"/> to section <paramref name="section"/> of <paramref name="gamespaceId"/>.</summary>
    public static SectionSubmission Submission(string gamespaceId, int section, params string[] answers) => new()
    {
        Id = gamespaceId,
        SectionIndex = section,
        Questions = [.. System.Linq.Enumerable.Select(answers, a => new AnswerSubmission { Answer = a })]
    };

    /// <summary>A dispatch to <paramref name="targetGroup"/> naming the VM <paramref name="targetName"/>.</summary>
    public static NewDispatch NewDispatch(string targetGroup, string targetName = "vm", string trigger = "ls") => new()
    {
        TargetGroup = targetGroup,
        TargetName = targetName,
        Trigger = trigger
    };
}
