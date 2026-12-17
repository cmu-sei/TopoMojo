// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

/// <summary>How the test host drops the shell's environment variables from the configuration it reads.</summary>
public class TestHostConfigurationTests
{
    [Fact]
    public void Environment_variables_are_dropped_from_chained_configuration_and_other_values_kept()
    {
        // A prefix no other test or shell uses, so the process-wide variable can't affect anything else.
        string prefix = $"TOPOMOJO_TEST_{Guid.NewGuid():N}_";
        Environment.SetEnvironmentVariable($"{prefix}Core__Leaked", "from-the-shell");
        try
        {
            // Shaped like the web host's: settings in memory, beside prefixed variables, chained into the host's.
            var web = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["contentRoot"] = "/app",
                    // Empty and null in the chained root: ChainedConfigurationProvider doesn't let them hide the outer values.
                    ["Core:Empty"] = "",
                    ["Core:Null"] = null,
                })
                .AddEnvironmentVariables(prefix)
                .Build();
            web["environment"] = "Production";
            var host = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Core:Kept"] = "kept",
                    ["Core:Empty"] = "outer",
                    ["Core:Null"] = "outer",
                })
                .AddConfiguration(web)
                .Build();
            Assert.Equal(("from-the-shell", "outer", "outer"), (host["Core:Leaked"], host["Core:Empty"], host["Core:Null"]));

            var values = TopoMojoAppFactory.WithoutEnvironment(host);

            Assert.False(values.ContainsKey("Core:Leaked"));
            Assert.Equal(("kept", "/app", "Production"), (values["Core:Kept"], values["contentRoot"], values["environment"]));
            Assert.Equal(("outer", "outer"), (values["Core:Empty"], values["Core:Null"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable($"{prefix}Core__Leaked", null);
        }
    }
}
