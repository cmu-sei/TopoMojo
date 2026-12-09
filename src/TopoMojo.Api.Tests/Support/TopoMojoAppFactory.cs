// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TopoMojo.Api.Data;
using TopoMojo.Api.Services;
using TopoMojo.Hypervisor;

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
/// (<see cref="TestDatabaseScope"/>: whatever any configuration source says, a request reaches only the
/// database of the test that sent it), the hypervisor (<see cref="FakeHypervisor"/>), the upload monitor
/// (<see cref="TestFileUploadMonitor"/>), the hosted services (removed, so nothing runs on its own), and
/// outbound HTTP (<see cref="OutboundHttp"/>). Every folder the application writes to is under a temporary
/// directory per factory, so nothing is written into the source tree.
/// </para>
/// </remarks>
public class TopoMojoAppFactory : WebApplicationFactory<Program>, ITestHttpHost
{
    private readonly System.Threading.Lock _creating = new();
    private IHost _host;

    public TopoMojoAppFactory() : this(HypervisorFlavor.VSphere)
    {
    }

    protected TopoMojoAppFactory(HypervisorFlavor flavor)
    {
        Hypervisor = new FakeHypervisor(flavor);
        Root = Path.Combine(Path.GetTempPath(), "topomojo-api-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(WebRoot);
    }

    /// <summary>The hypervisor every request of this host reaches. Assert on a key the test owns.</summary>
    public FakeHypervisor Hypervisor { get; }

    /// <summary>The requests, hub connections included, each test has running on the server (see <see cref="SessionRequestRecorder"/>).</summary>
    public SessionRequestRecorder SessionRequests { get; } = new();

    /// <summary>Answers every request the application makes over HTTP.</summary>
    public StubHttpMessageHandler OutboundHttp { get; } = new();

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
        // Only so AddTopoMojoData registers the Npgsql context pair that TestDatabaseScope replaces.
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

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseWebRoot(WebRoot);

        var settings = BaseSettings();

        foreach (var (key, value) in Settings())
            settings[key] = value;

        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(settings));

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();

            services.PostConfigure<AuthenticationOptions>(options =>
                options.SchemeMap[JwtBearerDefaults.AuthenticationScheme].HandlerType = typeof(TestAuthHandler));

            // TestDatabaseScope reads the request's session header through it; the application registers none.
            services.AddHttpContextAccessor();
            TestDatabaseScope.ReplaceRegistration<TopoMojoDbContext, TopoMojoDbContextPostgreSQL>(services);

            services.RemoveAll<IHypervisorService>();
            services.AddSingleton<IHypervisorService>(Hypervisor);

            services.AddSingleton<IStartupFilter>(new SessionRequestCounter(SessionRequests));

            services.RemoveAll<IFileUploadMonitor>();
            services.AddSingleton<IFileUploadMonitor, TestFileUploadMonitor>();

            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(OutboundHttp));
        });
    }

    /// <summary>Builds the one host, under a lock, and hands it to every caller.</summary>
    /// <remarks>
    /// <c>WebApplicationFactory.StartServer</c> takes no lock, so two tests asking for their first client at
    /// once would each build a host. Every way into the host goes through here.
    /// </remarks>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        lock (_creating)
        {
            return _host ??= base.CreateHost(builder);
        }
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
