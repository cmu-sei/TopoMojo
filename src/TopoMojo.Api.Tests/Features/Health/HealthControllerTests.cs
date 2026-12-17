// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System.Threading.Tasks;
using TopoMojo.Api.Features.Health;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests.Features.Health;

/// <summary><c>api/health/version</c> is anonymous: a probe reads it without signing in.</summary>
public class HealthControllerTests(DatabaseFixture fixture, TopoMojoAppFactory factory) : ApiTestBase(fixture, factory)
{
    [Fact]
    public async Task Version_is_served_to_an_anonymous_caller_as_the_api_assembly_version()
    {
        var response = await Client().GetAsync("api/health/version", Ct);

        await AssertStatus(System.Net.HttpStatusCode.OK, response);
        Assert.Equal(typeof(HealthController).Assembly.GetName().Version!.ToString(3), await response.Content.ReadAsStringAsync(Ct));
    }
}
