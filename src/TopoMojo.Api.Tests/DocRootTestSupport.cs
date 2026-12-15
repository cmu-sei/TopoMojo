// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AutoMapper;
using TopoMojo.Api.Data;
using TopoMojo.Api.Services;
using TopoMojo.Hypervisor;

namespace TopoMojo.Api.Tests;

/// <summary>
/// A throwaway document root plus the pieces needed to run services that touch it.
/// </summary>
internal sealed class DocRootFixture : IDisposable
{
    public string Root { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "topomojo-api-tests", Guid.NewGuid().ToString(), "docs");

    /// <param name="db">
    /// A context on the test's own database (<c>DatabaseTestBase.NewContext()</c>), which this disposes; none
    /// for a test of the files alone, which then has no <see cref="Store"/>.
    /// </param>
    public DocRootFixture(TopoMojoDbContext db = null)
    {
        Directory.CreateDirectory(Root);
        Db = db;
        Store = db is null ? null : new WorkspaceStore(db);
    }

    public TopoMojoDbContext Db { get; }
    public WorkspaceStore Store { get; }

    public static IMapper Mapper { get; } = new MapperConfiguration(
        cfg => cfg.AddMaps(typeof(WorkspaceService).Assembly)
    ).CreateMapper();

    public async Task<string> AddWorkspace(string id = null)
    {
        id ??= Guid.NewGuid().ToString("n");
        await Store.Create(new Data.Workspace { Id = id, Name = id });
        return id;
    }

    /// <summary>Write {id}.md and {id}/image.png the way DocumentController does.</summary>
    public void WriteDocuments(string id)
    {
        File.WriteAllText(DocPath(id), "# doc");
        Directory.CreateDirectory(ImageDir(id));
        File.WriteAllText(System.IO.Path.Combine(ImageDir(id), "image.png"), "png");
    }

    public string DocPath(string id) => System.IO.Path.Combine(Root, id + ".md");
    public string ImageDir(string id) => System.IO.Path.Combine(Root, id);

    public void Dispose()
    {
        Db?.Dispose();
        string parent = System.IO.Path.GetDirectoryName(Root);
        if (Directory.Exists(parent))
            Directory.Delete(parent, recursive: true);
    }
}

/// <summary>
/// An IHypervisorService that does nothing: every Task completes and every value is default.
/// </summary>
public class NullHypervisor : DispatchProxy
{
    public static IHypervisorService Create() => Create<IHypervisorService, NullHypervisor>();

    protected override object Invoke(MethodInfo targetMethod, object[] args)
    {
        Type type = targetMethod.ReturnType;

        if (type == typeof(Task))
            return Task.CompletedTask;

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            Type result = type.GetGenericArguments()[0];
            return typeof(Task)
                .GetMethod(nameof(Task.FromResult))
                .MakeGenericMethod(result)
                .Invoke(null, [result.IsValueType ? Activator.CreateInstance(result) : null]);
        }

        if (type == typeof(IReadOnlyList<char>))
            return Array.Empty<char>();

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

/// <summary>
/// A hypervisor whose ISO store is a list of "{scope}/{file}" names. Deleting through the datastore
/// API records the datastore path instead of touching anything.
/// </summary>
public class IsoHypervisor : NullHypervisor
{
    public static readonly string PublicBin = Guid.Empty.ToString();

    public List<string> Isos { get; } = [];
    public List<string> Deleted { get; } = [];
    public string FailOn { get; set; }
    public bool FailList { get; set; }

    public static (IHypervisorService Service, IsoHypervisor State) Create(params string[] isos)
    {
        var service = Create<IHypervisorService, IsoHypervisor>();
        var state = (IsoHypervisor)(object)service;
        state.Isos.AddRange(isos);
        return (service, state);
    }

    protected override object Invoke(MethodInfo targetMethod, object[] args)
    {
        switch (targetMethod.Name)
        {
            case nameof(IHypervisorService.GetAllIsoOptions):
                if (FailList)
                    return Task.FromException<VmOptions>(new InvalidOperationException("boom"));
                return Task.FromResult(new VmOptions { Iso = [.. Isos] });

            case nameof(IHypervisorService.GetVmIsoOptions):
                string key = (string)args[0];
                return Task.FromResult(new VmOptions
                {
                    Iso = [.. Isos.Where(x => x.StartsWith(key + "/") || x.StartsWith(PublicBin + "/"))]
                });

            case nameof(IHypervisorService.GetIsoDatastorePath):
                return $"iso/{args[0]}/{args[1]}";

            case nameof(IHypervisorService.GetIsoStorePathCandidates):
                return new[] { $"{args[0]}/{args[1]}" };

            case nameof(IHypervisorService.DeleteFileFromDatastore):
                string path = (string)args[0];
                if (FailOn is not null && path.EndsWith(FailOn))
                    return Task.FromException(new InvalidOperationException("boom"));
                Deleted.Add(path);
                Isos.Remove(path["iso/".Length..]);
                return Task.CompletedTask;

            default:
                return base.Invoke(targetMethod, args);
        }
    }
}
