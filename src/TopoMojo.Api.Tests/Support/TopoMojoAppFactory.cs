// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TopoMojo.Api.Data;
using TopoMojo.Api.Services;
using TopoMojo.Hypervisor;
using Xunit.Sdk;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// Hosts <c>TopoMojo.Api</c> in process over <c>TestServer</c>: the real <c>Startup</c>, the real
/// middleware chain, the real authorization policies, the real API key, ticket and cookie handlers and the
/// real claims transformation.
/// </summary>
/// <remarks>
/// <para>
/// One instance serves the whole run (<c>AssemblyFixtures.cs</c>); a subclass that overrides
/// <see cref="Settings"/> or the hypervisor flavour is a per-class factory (<c>IClassFixture</c>), because
/// <c>Startup</c> binds its settings once and options that change startup need a host of their own.
/// </para>
/// <para>
/// <see cref="Program.CreateHostBuilder"/> is the convention <c>WebApplicationFactory</c> looks for, so
/// <c>Program.Main</c> never runs: neither <c>LoadSettings</c> (the <c>appsettings*.conf</c> files) nor
/// <c>InitializeDatabase</c>. The environment is Production, so the error responses and registrations are
/// production's and the developer's user secrets are not loaded.
/// </para>
/// <para>
/// Only these are not the application's own: JWT bearer token validation (<see cref="TestAuthHandler"/>
/// is installed as the <c>Bearer</c> scheme's handler), the database registration
/// (<c>AddTestDatabase</c>: whatever any configuration source says, a request reaches only the
/// database of the test that sent it), the hypervisor (<see cref="FakeHypervisor"/>), the upload monitor
/// (<see cref="TestFileUploadMonitor"/>), the hosted services (removed, so nothing runs on its own), and
/// outbound HTTP (<c>OutboundHttp</c>). The host's log lines go to the output of the test whose request
/// wrote them. Every folder the application writes to is under a temporary
/// directory per factory, so nothing is written into the source tree.
/// </para>
/// </remarks>
public class TopoMojoAppFactory : CrucibleApiFactory<Program>
{
    /// <param name="diagnostics">
    /// Where host log lines no test owns go. xunit passes it to the run-wide host; a per-class factory
    /// has none, and writes those lines to the console.
    /// </param>
    public TopoMojoAppFactory(IMessageSink diagnostics = null) : this(HypervisorFlavor.VSphere, diagnostics)
    {
    }

    protected TopoMojoAppFactory(HypervisorFlavor flavor, IMessageSink diagnostics = null) : base(diagnostics)
    {
        Hypervisor = new FakeHypervisor(flavor);
        Root = Path.Combine(Path.GetTempPath(), "topomojo-api-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(WebRoot);
    }

    /// <summary>The hypervisor every request of this host reaches. Assert on a key the test owns.</summary>
    public FakeHypervisor Hypervisor { get; }

    /// <summary>The temporary directory every folder this host writes to lives under.</summary>
    public string Root { get; }

    /// <summary>The web root: static files, documents and the theme background, as in production's layout.</summary>
    public string WebRoot => Path.Combine(Root, "wwwroot");

    public string TopoRoot => WebRoot;

    public string DocRoot => Path.Combine(WebRoot, "docs");

    public string IsoRoot => Path.Combine(WebRoot, "isos");

    public string TempRoot => Path.Combine(Root, "temp");

    public string SharedFolder => Path.Combine(Root, "cache");

    /// <summary>Configuration a subclass adds to, or overrides, the run-wide settings.</summary>
    protected virtual IEnumerable<KeyValuePair<string, string>> Settings() => [];

    /// <summary>The configuration every host starts with.</summary>
    private Dictionary<string, string> BaseSettings() => new()
    {
        // Only so AddTopoMojoData registers the Npgsql context pair that AddTestDatabase replaces.
        ["Database:Provider"] = "PostgreSQL",
        ["Database:ConnectionString"] = "Host=unused.invalid;Database=unused",
        ["Pod:Url"] = "",
        ["Cache:RedisUrl"] = "",
        ["Cache:SharedFolder"] = SharedFolder,
        ["FileUpload:TopoRoot"] = TopoRoot,
        ["FileUpload:IsoRoot"] = IsoRoot,
        ["FileUpload:DocRoot"] = DocRoot,
        ["FileUpload:TempRoot"] = TempRoot,
        ["Oidc:Authority"] = "http://oidc.invalid",
        ["Oidc:Audience"] = "topomojo-api",
        ["OpenTelemetry:Enabled"] = "false",
        // In a Debug build AddSwagger lists the relative folder "bin" for the XML docs, which the test
        // process's working directory has none of, so every request that builds the Swagger options fails.
        ["OpenApi:Enabled"] = "false",
        ["Logging:LogLevel:Default"] = "Warning",
        ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
    };

    /// <summary>
    /// Every value of <paramref name="root"/> as its providers other than environment variables give it,
    /// looking through chained configuration (where the web host adds its ASPNETCORE_ variables) too.
    /// </summary>
    internal static Dictionary<string, string> WithoutEnvironment(IConfigurationRoot root)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // In provider order, so a later provider's value wins as it does in the root.
        foreach (var provider in root.Providers)
        {
            if (provider is EnvironmentVariablesConfigurationProvider)
                continue;

            if (provider is ChainedConfigurationProvider { Configuration: IConfigurationRoot inner })
            {
                // As ChainedConfigurationProvider reads it: an empty value there doesn't hide an earlier one.
                foreach (var (key, value) in WithoutEnvironment(inner))
                {
                    if (!string.IsNullOrEmpty(value))
                        values[key] = value;
                }
                continue;
            }

            foreach (var (key, _) in root.AsEnumerable())
            {
                if (provider.TryGet(key, out string value))
                    values[key] = value;
            }
        }

        return values;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.UseEnvironment("Production");
        builder.UseWebRoot(WebRoot);

        var settings = BaseSettings();

        foreach (var (key, value) in Settings())
            settings[key] = value;

        builder.ConfigureAppConfiguration(configuration =>
        {
            // A setting in the shell that runs the tests (Core__..., DOTNET_Core__..., ASPNETCORE_Core__...) must not
            // change what a test sees, so the host reads the application's own files and these settings only.
            foreach (var source in configuration.Sources.OfType<EnvironmentVariablesConfigurationSource>().ToList())
                configuration.Sources.Remove(source);

            // The host's own configuration, chained in, reads DOTNET_ and ASPNETCORE_ variables; keep the rest of it.
            for (int i = 0; i < configuration.Sources.Count; i++)
            {
                if (configuration.Sources[i] is ChainedConfigurationSource { Configuration: IConfigurationRoot host })
                    configuration.Sources[i] = new MemoryConfigurationSource { InitialData = WithoutEnvironment(host) };
            }

            configuration.AddInMemoryCollection(settings);
        });

        builder.ConfigureTestServices(services =>
        {
            // Program.CreateHostBuilder resolves no context at startup, so a context resolves only in a request.
            services.AddTestDatabase<TopoMojoDbContext, TopoMojoDbContextPostgreSQL>();

            // The Bearer scheme gets the test handler; every TopoMojo policy names its schemes, and the API
            // key, ticket and cookie schemes stay real beside it, as do the application's default schemes.
            services.AddTestAuthentication(options =>
            {
                options.Schemes.Clear();
                options.Schemes.Add(JwtBearerDefaults.AuthenticationScheme);
                options.SetDefaultScheme = false;
                // TopoMojo's user ids are strings; a test may seed one that is no Guid.
                options.RequireGuidUser = false;
                // TopoMojo reads claims only a token carries (the IdP roles, a service client's id).
                options.ClaimHeaders = true;
            });

            services.RemoveAll<IHypervisorService>();
            services.AddSingleton<IHypervisorService>(Hypervisor);

            services.RemoveAll<IFileUploadMonitor>();
            services.AddSingleton<IFileUploadMonitor, TestFileUploadMonitor>();
        });
    }

    public override async System.Threading.Tasks.ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        RemoveRoot();
        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing)
            RemoveRoot();
    }

    private void RemoveRoot()
    {
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }
}
