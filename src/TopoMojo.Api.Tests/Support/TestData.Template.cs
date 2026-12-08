// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

namespace TopoMojo.Api.Tests.Support;

public static partial class TestData
{
    /// <summary>A favorite of <paramref name="templateId"/> held by <paramref name="userId"/>.</summary>
    public static Data.TemplateFavorite TemplateFavorite(string userId, string templateId) => new()
    {
        UserId = userId,
        TemplateId = templateId
    };
}
