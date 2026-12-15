// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using TopoMojo.Api.Data;
using TopoMojo.Api.Extensions;
using TopoMojo.Api.Models;
using TopoMojo.Hypervisor;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// Object mothers: entities with valid defaults and a fresh id each, never ids shared across tests,
/// because the claims cache and the distributed cache live for the whole host.
/// </summary>
public static partial class TestData
{
    /// <summary>The options <c>BaseService.JsonOptions</c> reads and writes challenge specs with.</summary>
    public static readonly JsonSerializerOptions ChallengeJson = new()
    {
        AllowTrailingCommas = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>An id in the form the API makes them: 32 hex characters, no dashes.</summary>
    /// <summary>
    /// The SHA-256 of <paramref name="value"/> as lowercase hex, the form TopoMojo stores grader keys in.
    /// Computed here rather than with TopoMojo's helper, so a change to that helper shows up as a failure.
    /// </summary>
    public static string Sha256Hex(string value) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    public static string NewId() => Guid.NewGuid().ToString("n");

    /// <summary>
    /// A workspace with a valid challenge spec of one variant, so a gamespace can be registered from it.
    /// </summary>
    public static Data.Workspace Workspace(
        string name = null,
        string audience = null,
        ChallengeSpec challenge = null,
        bool published = false,
        int durationMinutes = 0,
        string templateScope = "")
    {
        var now = DateTimeOffset.UtcNow;

        return new Data.Workspace
        {
            Id = NewId(),
            Name = name ?? $"Workspace {Short()}",
            Description = "A workspace",
            Author = "Tester",
            Audience = audience ?? "",
            TemplateScope = templateScope,
            TemplateLimit = 3,
            IsPublished = published,
            DurationMinutes = durationMinutes,
            WhenCreated = now,
            LastActivity = now,
            Challenge = JsonSerializer.Serialize(challenge ?? Challenge(), ChallengeJson)
        };
    }

    /// <summary>A challenge spec of one variant holding one section of the given questions.</summary>
    public static ChallengeSpec Challenge(params QuestionSpec[] questions) => new()
    {
        Text = "Challenge text",
        Variants = [Variant(questions)]
    };

    /// <summary>A variant of one section holding <paramref name="questions"/> (one question when none).</summary>
    public static VariantSpec Variant(params QuestionSpec[] questions) => new()
    {
        Text = "Variant text",
        Sections = [Section(questions.Length > 0 ? questions : [Question("answer")])]
    };

    public static SectionSpec Section(params QuestionSpec[] questions) => new()
    {
        Name = "Section",
        Text = "Section text",
        Questions = [.. questions]
    };

    public static QuestionSpec Question(string answer, float weight = 0, AnswerGrader grader = AnswerGrader.Match) => new()
    {
        Text = $"What is {answer}?",
        Answer = answer,
        Weight = weight,
        Grader = grader
    };

    /// <summary>
    /// A gamespace on <paramref name="workspace"/>, managed by <paramref name="managerId"/>, carrying the
    /// workspace's first variant as its challenge (what <c>GamespaceService.Create</c> stores).
    /// </summary>
    public static Data.Gamespace Gamespace(
        Data.Workspace workspace,
        string managerId,
        bool started = true,
        bool ended = false,
        bool expired = false,
        bool allowReset = true,
        string graderKey = null,
        ChallengeSpec challenge = null)
    {
        var now = DateTimeOffset.UtcNow;
        var spec = challenge ?? JsonSerializer.Deserialize<ChallengeSpec>(workspace.Challenge, ChallengeJson);
        spec.Challenge ??= spec.Variants.FirstOrDefault();
        spec.Challenge?.SetQuestionWeights();
        if (spec.MaxPoints == 0)
            spec.MaxPoints = 100;

        return new Data.Gamespace
        {
            Id = NewId(),
            Name = workspace.Name,
            WorkspaceId = workspace.Id,
            ManagerId = managerId,
            ManagerName = "Manager",
            WhenCreated = now.AddMinutes(-10),
            StartTime = started ? now.AddMinutes(-5) : DateTimeOffset.MinValue,
            EndTime = ended ? now.AddMinutes(-1) : DateTimeOffset.MinValue,
            ExpirationTime = expired ? now.AddMinutes(-1) : now.AddHours(1),
            AllowReset = allowReset,
            GraderKey = graderKey is null ? null : Sha256Hex(graderKey),
            Challenge = JsonSerializer.Serialize(spec, ChallengeJson)
        };
    }

    /// <summary>A template in <paramref name="workspaceId"/> with a vSphere-shaped detail.</summary>
    public static Data.Template Template(
        string workspaceId,
        string name = null,
        string detail = null,
        string audience = null,
        bool published = false,
        bool linked = false,
        string parentId = null)
    {
        string id = NewId();
        name ??= $"vm{Short()}";

        return new Data.Template
        {
            Id = id,
            Name = name,
            WorkspaceId = workspaceId,
            Description = "A template",
            Audience = audience,
            IsPublished = published,
            IsLinked = linked,
            ParentId = parentId,
            Networks = "lan",
            Detail = linked ? null : detail ?? VSphereDetail(workspaceId ?? Guid.Empty.ToString(), name),
            WhenCreated = DateTimeOffset.UtcNow
        };
    }

    /// <summary>A vSphere template detail: disks as <c>[ds] folder/disk.vmdk</c>.</summary>
    public static string VSphereDetail(string folder, string disk) => JsonSerializer.Serialize(new VmTemplate
    {
        Name = disk,
        Ram = 4,
        Cpu = "1x2",
        Adapters = 1,
        Eth = [new VmNet { Net = "lan", Type = "e1000" }],
        Disks = [new VmDisk { Path = $"[ds] {folder}/{disk}.vmdk", Controller = "lsilogic", Size = 10 }]
    });

    /// <summary>A Proxmox template detail: a template VM rather than disk files.</summary>
    public static string ProxmoxDetail(string templateVm) => JsonSerializer.Serialize(new VmTemplate
    {
        Name = templateVm,
        Ram = 4,
        Cpu = "1x2",
        Adapters = 1,
        Template = templateVm,
        Eth = [new VmNet { Net = "lan", Type = "virtio" }],
        Disks = []
    });

    public static Data.Dispatch Dispatch(string targetGroup, string trigger = "ls") => new()
    {
        Id = NewId(),
        TargetGroup = targetGroup,
        TargetName = "vm",
        Trigger = trigger,
        WhenCreated = DateTimeOffset.UtcNow,
        WhenUpdated = DateTimeOffset.UtcNow
    };

    /// <summary>A short random token for names, so two tests' rows never collide.</summary>
    public static string Short() => Guid.NewGuid().ToString("n")[..8];

    /// <summary>The challenge spec stored on a gamespace row.</summary>
    public static ChallengeSpec StoredChallenge(Data.Gamespace gamespace) =>
        JsonSerializer.Deserialize<ChallengeSpec>(gamespace.Challenge, ChallengeJson);

    /// <summary>The challenge spec stored on a workspace row.</summary>
    public static ChallengeSpec StoredChallenge(Data.Workspace workspace) =>
        JsonSerializer.Deserialize<ChallengeSpec>(workspace.Challenge ?? "{}", ChallengeJson);

    internal static IEnumerable<T> Many<T>(int count, Func<int, T> make) => Enumerable.Range(0, count).Select(make);
}
