// Copyright 2025 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using TopoMojo.Api.Services;
using TopoMojo.HostedServices;
using Crucible.Common.ServiceDefaults;

namespace TopoMojo.Api
{
    public class Startup
    {
        public Startup(IConfiguration configuration, IHostEnvironment env)
        {
            Configuration = configuration;

            Environment = env;

            Settings = Configuration.Get<AppSettings>() ?? new AppSettings();

            Settings.Core.DocPath = Settings.FileUpload.DocRoot;
            Settings.Pod.Tenant = Settings.Core.Tenant;

            Settings.Cache.SharedFolder = Path.Combine(
                env.ContentRootPath,
                Settings.Cache.SharedFolder ?? ""
            );

            if (env.IsDevelopment())
                Settings.Oidc.RequireHttpsMetadata = false;
        }

        public IHostEnvironment Environment { get; }
        public IConfiguration Configuration { get; }
        AppSettings Settings { get; }

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddMvc(options =>
            {
                options.InputFormatters.Insert(0, new TextMediaTypeFormatter());
            })
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.Converters
                    .Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
                options.JsonSerializerOptions.Converters
                    .Add(new JsonDateTimeConverter());
            });

            services.ConfigureForwarding(Settings.Headers.Forwarding);

            services.AddCors(
                opt => opt.AddPolicy(
                    Settings.Headers.Cors.Name,
                    Settings.Headers.Cors.Build()
                )
            );

            if (Settings.OpenApi.Enabled)
                services.AddSwagger(Settings.Oidc, Settings.OpenApi);

            services.AddCache(() => Settings.Cache);

            services.AddDataProtection()
                .SetApplicationName(AppConstants.DataProtectionPurpose)
                .PersistKeys(() => Settings.Cache);

            services.AddSignalRHub();

            services.AddFileUpload(Settings.FileUpload);

            if (Environment.IsDevelopment().Equals(false))
            {
                services.AddHostedService<JanitorHostedService>();
            }

            // Configure TopoMojo
            services
                .AddTopoMojo(Settings)
                .AddTopoMojoData(Settings.Database.Provider, Settings.Database.ConnectionString)
                .AddTopoMojoHypervisor(() => Settings.Pod, Settings.FileUpload)
                .AddSingleton(
                    new AutoMapper.MapperConfiguration(cfg =>
                    {
                        cfg.AddTopoMojoMaps();
                    }).CreateMapper()
                );

            // Configure Auth
            services.AddConfiguredAuthentication(Settings.Oidc);
            services.AddConfiguredAuthorization();
            services.AddSingleton(Settings);

            // add Crucible Common Service Defaults with configuration from appsettings
            services.AddServiceDefaults(Environment, Configuration, openTelemetryOptions =>
            {
                // Bind configuration from appsettings.json "OpenTelemetry" section
                var telemetrySection = Configuration.GetSection("OpenTelemetry");
                if (telemetrySection.Exists())
                {
                    telemetrySection.Bind(openTelemetryOptions);
                }
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseJsonExceptions();

            if (!string.IsNullOrEmpty(Settings.PathBase))
                app.UsePathBase(Settings.PathBase);

            if (Settings.Headers.LogHeaders)
                app.UseHeaderInspection();

            if (!string.IsNullOrEmpty(Settings.Headers.Forwarding.TargetHeaders))
                app.UseForwardedHeaders();

            if (Settings.Headers.UseHsts)
                app.UseHsts();

            app.UseRouting();

            app.UseCors(Settings.Headers.Cors.Name);

            app.UseStaticFiles();

            app.UseAuthentication();

            app.UseAuthorization();

            WarnOnDisabledRoleMapping(app);

            ValidateTempStorage(Settings.FileUpload);
            CleanupStaleTempFiles(Settings.FileUpload);

            if (Settings.OpenApi.Enabled)
                app.UseConfiguredSwagger(Settings.OpenApi, Settings.Oidc.Audience, Settings.PathBase);

            app.UseEndpoints(ep =>
            {
                ep.MapHub<Hubs.AppHub>("/hub").RequireAuthorization();

                ep.MapControllers().RequireAuthorization();
            });
        }

        private void WarnOnDisabledRoleMapping(IApplicationBuilder app)
        {
            var disabled = Settings.Oidc.UserRolesClaimMap
                .Where(m => Enum.TryParse<TopoMojo.Api.Models.UserRole>(m.Value, out var role) && role == TopoMojo.Api.Models.UserRole.Disabled)
                .Select(m => m.Key)
                .ToArray();

            if (disabled.Length == 0)
                return;

            app.ApplicationServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger<Startup>()
                .LogWarning(
                    "Oidc:UserRolesClaimMap maps {claims} to Disabled; the identity provider can't disable a user, so these entries are ignored",
                    string.Join(", ", disabled));
        }

        private void ValidateTempStorage(FileUploadOptions options)
        {
            if (!options.UseDatastoreApi || string.IsNullOrEmpty(options.TempRoot))
                return;

            string tempRoot = Path.GetFullPath(options.TempRoot);

            if (tempRoot.StartsWith("/tmp") || tempRoot.StartsWith(Path.GetTempPath()))
            {
                Console.WriteLine($"WARNING: TempRoot ({options.TempRoot}) is on ephemeral storage.");
                Console.WriteLine("For production with large ISO uploads, mount a persistent volume (e.g., EFS) to prevent node crashes.");
            }
        }

        private void CleanupStaleTempFiles(FileUploadOptions options)
        {
            if (!options.UseDatastoreApi || string.IsNullOrEmpty(options.TempRoot))
                return;

            try
            {
                if (!Directory.Exists(options.TempRoot))
                    return;

                var cutoff = DateTimeOffset.UtcNow.AddHours(-options.TempFileExpirationHours);
                var deletedCount = 0;

                foreach (var file in Directory.GetFiles(options.TempRoot, "*.*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var fileInfo = new FileInfo(file);
                        if (fileInfo.LastWriteTimeUtc < cutoff)
                        {
                            File.Delete(file);
                            deletedCount++;
                        }
                    }
                    catch
                    {
                        // Ignore errors on individual files
                    }
                }

                if (deletedCount > 0)
                    Console.WriteLine($"Cleaned up {deletedCount} stale temp files from {options.TempRoot}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to cleanup temp files: {ex.Message}");
            }
        }
    }
}
