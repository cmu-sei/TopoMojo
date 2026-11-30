// Copyright 2025 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;
using TopoMojo.Api.Extensions;
using TopoMojo.Hypervisor;

namespace TopoMojo.Api.Models
{
    public class Workspace
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Tags { get; set; }
        public string Author { get; set; }
        public string Audience { get; set; }
        public DateTimeOffset WhenCreated { get; set; }
        public string TemplateScope { get; set; }
        public int TemplateLimit { get; set; }
        public int DurationMinutes { get; set; }
        public string Challenge { get; set; }
        public Worker[] Workers { get; set; }
        public Template[] Templates { get; set; }
    }

    public class WorkspaceSummary
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Slug => Name.ToSlug();
        public string Description { get; set; }
        public string Tags { get; set; }
        public string Text { get; set; }
        public string Audience { get; set; }
        public string Author { get; set; }
        public int DurationMinutes { get; set; }
        public DateTimeOffset WhenCreated { get; set; }
        public DateTimeOffset LastActivity { get; set; }
    }

    public class NewWorkspace
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public string Tags { get; set; }
        public string Audience { get; set; }
        public string Author { get; set; }
        public string Challenge { get; set; }
        public string Document { get; set; }
        public string TemplateScope { get; set; }
        public int TemplateLimit { get; set; }
    }

    public class RestrictedChangedWorkspace
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Tags { get; set; }
        public string Author { get; set; }
        public string Audience { get; set; }
        public int DurationMinutes { get; set; }
    }

    public class ChangedWorkspace
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Tags { get; set; }
        public string Author { get; set; }
        public string Audience { get; set; }
        public string TemplateScope { get; set; }
        public int TemplateLimit { get; set; }
        public int DurationMinutes { get; set; }
    }

    public class JoinCode
    {
        public string Id { get; set; }
        public string Code { get; set; }
    }

    public class Worker
    {
        public string WorkspaceId { get; set; }
        public string SubjectName { get; set; }
        public string SubjectId { get; set; }
        public Permission Permission { get; set; }
        public bool CanManage => Permission.HasFlag(Permission.Manager);
        public bool CanEdit => Permission.HasFlag(Permission.Editor);
    }

    public class WorkspaceSearch : Search
    {
        [BindProperty(Name = "aud")] public string Audience { get; set; }
        [BindProperty(Name = "scope")] public string Scope { get; set; }
        [BindProperty(Name = "doc")] public int Doc { get; set; }
        [SwaggerIgnore][JsonIgnore] public bool WantsAudience => string.IsNullOrEmpty(Audience).Equals(false);
        [SwaggerIgnore][JsonIgnore] public bool WantsManaged => Filter.Contains("my");
        [SwaggerIgnore][JsonIgnore] public bool WantsDoc => Doc > 0;
        [SwaggerIgnore][JsonIgnore] public bool WantsPartialDoc => Doc == 1;
    }

    public class ClientAudience
    {
        public string Scope { get; set; }
        public string Audience { get; set; }
    }

    public class WorkspaceStats
    {
        public string Id { get; set; }
        public int ActiveGamespaceCount { get; set; }
        public int LaunchCount { get; set; }
        public DateTimeOffset LastActivity { get; set; }
    }

    public class WorkspaceCapacityRequest
    {
        public const int MaxCount = 1000;
        public const int MaxPlayers = 1000;

        /// <summary>
        /// Number of gamespaces the facilitator intends to launch.
        /// </summary>
        public int Count { get; set; } = 1;

        /// <summary>
        /// Players per gamespace. Only matters for templates whose replicas follow the
        /// player count.
        /// </summary>
        public int Players { get; set; } = 1;
    }

    public class WorkspaceCapacity
    {
        public string WorkspaceId { get; set; }
        public string Provider { get; set; }
        public DateTimeOffset AsOf { get; set; }
        public int Requested { get; set; }

        /// <summary>
        /// Additional gamespaces that fit in free memory after headroom. Null when the
        /// workspace has no templates, so nothing limits it.
        /// </summary>
        public int? Fits { get; set; }
        public bool Sufficient { get; set; }

        /// <summary>
        /// True when a template's size depends on a challenge macro that is only resolved at
        /// launch, so no fit is reported. Fits is null and Sufficient is true.
        /// </summary>
        public bool EstimateUnknown { get; set; }

        /// <summary>
        /// What caps the fit when fewer gamespaces fit than were requested: "memory" when
        /// host memory does, "pool" when a resource pool limit does. Null when everything
        /// requested fits.
        /// </summary>
        public string LimitedBy { get; set; }
        public int HeadroomPercent { get; set; }

        /// <summary>
        /// How the hypervisor places this workspace's vms: "spread" when each vm can go to
        /// any node of the cluster or host a gamespace is sent to, "node" when a gamespace
        /// has to fit whole on one node.
        /// </summary>
        public string Placement { get; set; }
        public WorkspaceDemand PerInstance { get; set; }
        /// <summary>
        /// Cluster-wide memory and cpu figures. Admins only; null for everyone else, who get
        /// the fit without the size of the hypervisor behind it.
        /// </summary>
        public long? MemoryFreeMb { get; set; }
        public long? MemoryTotalMb { get; set; }
        public int? CpuCores { get; set; }
        public double? CpuUsagePercent { get; set; }

        /// <summary>
        /// Per-host figures. Admins only; empty for everyone else.
        /// </summary>
        public HypervisorCapacityNode[] Nodes { get; set; } = [];
    }

    public class WorkspaceDemand
    {
        public int VmCount { get; set; }
        public long MemoryMb { get; set; }
        public int Vcpu { get; set; }

        /// <summary>
        /// A template's ram could not be read because it holds a challenge macro.
        /// </summary>
        [JsonIgnore]
        public bool MemoryUnknown { get; set; }

        /// <summary>
        /// Memory of each vm, replicas expanded. Used to pack vms onto nodes.
        /// </summary>
        [JsonIgnore]
        public long[] VmMemoryMb { get; set; } = [];
    }
}
