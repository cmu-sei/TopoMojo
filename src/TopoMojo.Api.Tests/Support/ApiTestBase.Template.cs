// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Threading.Tasks;

namespace TopoMojo.Api.Tests.Support;

public abstract partial class ApiTestBase
{
    /// <summary>
    /// A workspace holding one template of its own (unlinked, with a vSphere disk in the workspace's
    /// folder), both saved. The template's options are the mother's unless given.
    /// </summary>
    protected async Task<(Data.Workspace Workspace, Data.Template Template)> SeedWorkspaceTemplate(
        string audience = null,
        bool published = false,
        string templateScope = "")
    {
        var workspace = TestData.Workspace(templateScope: templateScope);
        var template = TestData.Template(workspace.Id, audience: audience, published: published);
        await Seed(workspace, template);

        return (workspace, template);
    }

    /// <summary>
    /// A template linked to <paramref name="parent"/> in a new workspace of its own, both saved: what
    /// <c>POST api/template</c> makes.
    /// </summary>
    protected async Task<(Data.Workspace Workspace, Data.Template Template)> SeedLinkedTemplate(Data.Template parent)
    {
        var workspace = TestData.Workspace();
        var template = TestData.Template(workspace.Id, linked: true, parentId: parent.Id);
        await Seed(workspace, template);

        return (workspace, template);
    }
}
