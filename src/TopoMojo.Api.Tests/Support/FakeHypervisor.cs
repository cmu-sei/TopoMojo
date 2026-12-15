// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TopoMojo.Hypervisor;
using TopoMojo.Hypervisor.Extensions;
using TopoMojo.Hypervisor.Proxmox;
using TopoMojo.Hypervisor.vSphere;

namespace TopoMojo.Api.Tests.Support;

/// <summary>The two hypervisors TopoMojo drives, which shape template details, ISO paths and guest settings.</summary>
public enum HypervisorFlavor
{
    VSphere,
    Proxmox
}

/// <summary>One call that reached the hypervisor: the method name and its arguments.</summary>
public sealed record HypervisorCall(string Method, object[] Args)
{
    /// <summary>True when any argument names <paramref name="key"/>: a VM id or name, a tag, a path.</summary>
    public bool Mentions(string key) => Args.Any(arg => FakeHypervisor.Mentions(arg, key));
}

/// <summary>
/// A test-owned <see cref="IHypervisorService"/> in a vSphere or a Proxmox shape, recording every call.
/// </summary>
/// <remarks>
/// <para>
/// VM state lives in memory, as in the built-in mock. VMs are named <c>name#isolationTag</c>, the form the
/// API's VM gates read the isolation tag from. Every call is recorded with its arguments, so a test asserts
/// what reached the hypervisor (and, for a refused request, that nothing did) by a key it owns: a
/// gamespace or workspace id, a VM id, a datastore path.
/// </para>
/// <para>
/// The flavour decides what the API's hypervisor-shaped code paths see: the guest setting separators (the
/// real services' public <c>GuestSettingSeparatorSet</c>), the ISO path functions, and the template sources
/// field. Proxmox ISO paths come from the real <see cref="ProxmoxIsoNaming"/> the Proxmox service delegates
/// to; vSphere's two path sanitizers are private to <see cref="VSphereHypervisorService"/>, so they are copied
/// here, and <c>FakeHypervisorTests</c> compares them with a real instance.
/// </para>
/// </remarks>
public sealed class FakeHypervisor(HypervisorFlavor flavor, HypervisorServiceConfiguration options = null) : IHypervisorService
{
    private readonly ConcurrentDictionary<string, Vm> _vms = new();
    private readonly ConcurrentQueue<HypervisorCall> _calls = new();
    private readonly ConcurrentDictionary<(string Method, string Key), Exception> _failures = new();
    private readonly ConcurrentDictionary<string, string[]> _isos = new();
    private readonly ConcurrentDictionary<string, string[]> _nets = new();
    private readonly ConcurrentDictionary<string, VmConsole> _consoles = new();
    private readonly ConcurrentDictionary<string, byte[]> _uploads = new();

    public HypervisorFlavor Flavor { get; } = flavor;

    public HypervisorServiceConfiguration Options { get; } = options ?? new HypervisorServiceConfiguration
    {
        HypervisorType = flavor == HypervisorFlavor.Proxmox ? HypervisorType.Proxmox : HypervisorType.Vsphere
    };

    public string Version => $"fake-{Flavor}".ToLowerInvariant();

    public IReadOnlyList<char> GuestSettingSeparators => Flavor == HypervisorFlavor.Proxmox
        ? ProxmoxHypervisorService.GuestSettingSeparatorSet
        : VSphereHypervisorService.GuestSettingSeparatorSet;

    /// <summary>The template sources <see cref="GetTemplateSourceOptions"/> answers with.</summary>
    public TemplateSource[] TemplateSources { get; set; } = [];

    /// <summary>Every call so far, in order.</summary>
    public IReadOnlyList<HypervisorCall> Calls => [.. _calls];

    /// <summary>The calls whose arguments name <paramref name="key"/>.</summary>
    public HypervisorCall[] CallsMentioning(string key) => [.. _calls.Where(c => c.Mentions(key))];

    /// <summary>The calls to <paramref name="method"/> whose arguments name <paramref name="key"/>.</summary>
    public HypervisorCall[] CallsTo(string method, string key) =>
        [.. _calls.Where(c => c.Method == method && c.Mentions(key))];

    /// <summary>Makes every later call to <paramref name="method"/> that names <paramref name="key"/> throw.</summary>
    public void FailWhen(string method, string key, Exception exception) => _failures[(method, key)] = exception;

    /// <summary>The ISO options <see cref="GetVmIsoOptions"/> answers for <paramref name="key"/>.</summary>
    public void SetIsos(string key, params string[] isos) => _isos[key] = isos;

    /// <summary>The network options <see cref="GetVmNetOptions"/> answers for <paramref name="key"/>.</summary>
    public void SetNets(string key, params string[] nets) => _nets[key] = nets;

    /// <summary>The console <see cref="Display"/> answers for the VM <paramref name="id"/>.</summary>
    public void SetConsole(string id, VmConsole console) => _consoles[id] = console;

    /// <summary>Adds a VM as if it had been deployed, and returns it.</summary>
    public Vm AddVm(string name, string isolationTag, VmPowerState state = VmPowerState.Running)
    {
        var vm = new Vm
        {
            Id = Guid.NewGuid().ToString(),
            Name = $"{name}#{isolationTag}",
            Status = "deployed",
            State = state,
            HypervisorType = Options.HypervisorType
        };
        _vms[vm.Id] = vm;

        return vm;
    }

    /// <summary>The VMs currently in memory whose name carries <paramref name="isolationTag"/>.</summary>
    public Vm[] VmsTagged(string isolationTag) =>
        [.. _vms.Values.Where(v => v.Name.EndsWith($"#{isolationTag}", StringComparison.Ordinal))];

    /// <summary>
    /// A VM the fake doesn't hold loads as the real services answer it: null on vSphere, and on Proxmox a
    /// VM with no id.
    /// </summary>
    public Task<Vm> Load(string id) => Record(nameof(Load), () => Task.FromResult(
        Copy(Lookup(id)) ?? (Flavor == HypervisorFlavor.Proxmox ? new Vm { Id = null, HypervisorType = HypervisorType.Proxmox } : null)), id);

    public Task<Vm> Start(string id) => Record(nameof(Start), () => Task.FromResult(SetState(id, VmPowerState.Running)), id);

    public Task<Vm> Stop(string id) => Record(nameof(Stop), () => Task.FromResult(SetState(id, VmPowerState.Off)), id);

    public Task<Vm> Save(string id) => Record(nameof(Save), () => Task.FromResult(Copy(Require(id))), id);

    public Task<Vm> Revert(string id) => Record(nameof(Revert), () => Task.FromResult(Copy(Require(id))), id);

    public Task<Vm> Delete(string id) => Record(nameof(Delete), () =>
    {
        var vm = Require(id);
        _vms.TryRemove(vm.Id, out _);
        vm.Status = "deleted";

        return Task.FromResult(Copy(vm));
    }, id);

    public Task StartAll(string target) => Record(nameof(StartAll), () =>
    {
        foreach (var vm in Matching(target))
            vm.State = VmPowerState.Running;

        return Task.CompletedTask;
    }, target);

    public Task StopAll(string target) => Record(nameof(StopAll), () =>
    {
        foreach (var vm in Matching(target))
            vm.State = VmPowerState.Off;

        return Task.CompletedTask;
    }, target);

    public Task DeleteAll(string target) => Record(nameof(DeleteAll), () =>
    {
        foreach (var vm in Matching(target))
            _vms.TryRemove(vm.Id, out _);

        return Task.CompletedTask;
    }, target);

    public Task<Vm> ChangeState(VmOperation op) => Record(nameof(ChangeState), () => op.Type switch
    {
        VmOperationType.Start or VmOperationType.Reset => Task.FromResult(SetState(op.Id, VmPowerState.Running)),
        VmOperationType.Stop => Task.FromResult(SetState(op.Id, VmPowerState.Off)),
        VmOperationType.Delete => Delete(op.Id),
        _ => Task.FromResult(Copy(Require(op.Id)))
    }, op);

    public Task<Vm> ChangeConfiguration(string id, VmKeyValue change, bool privileged = false) =>
        Record(nameof(ChangeConfiguration), () => Task.FromResult(Copy(Require(id))), id, change, privileged);

    public Task<Vm> Deploy(VmTemplate template, bool privileged = false) =>
        Record(nameof(Deploy), () => Task.FromResult(Copy(DeployOne(template))), template, privileged);

    public Task Deploy(DeploymentContext ctx, bool wait = false) => Record(nameof(Deploy), () =>
    {
        foreach (var template in ctx.Templates)
            DeployOne(template);

        return Task.CompletedTask;
    }, ctx, wait);

    public Task SetAffinity(string isolationTag, Vm[] vms, bool start) =>
        Record(nameof(SetAffinity), () => Task.CompletedTask, isolationTag, vms, start);

    public Task<Vm> Refresh(VmTemplate template) => Record(nameof(Refresh), () =>
    {
        string name = TaggedName(template);
        var existing = _vms.Values.FirstOrDefault(v => v.Name == name);

        return Task.FromResult(existing is not null
            ? Copy(existing, status: "deployed")
            : new Vm { Name = name, Status = "initialized", HypervisorType = Options.HypervisorType });
    }, template);

    public Task<Vm[]> Find(string searchText) => Record(nameof(Find), () => Task.FromResult<Vm[]>(
        string.IsNullOrEmpty(searchText)
            ? [.. _vms.Values.Select(v => Copy(v))]
            : [.. _vms.Values.Where(v => v.Id.Contains(searchText) || v.Name.Contains(searchText)).Select(v => Copy(v))]
    ), searchText);

    public Task<int> CreateDisks(VmTemplate template) =>
        Record(nameof(CreateDisks), () => Task.FromResult(100), template);

    public Task<int[]> VerifyDisks(VmTemplate template) =>
        Record(nameof(VerifyDisks), () => Task.FromResult<int[]>([.. (template.Disks ?? []).Select(_ => 100)]), template);

    public Task DeleteDisks(VmTemplate template) => Record(nameof(DeleteDisks), () => Task.CompletedTask, template);

    public Task<VmConsole> Display(string id) => Record(nameof(Display), () =>
    {
        if (_consoles.TryGetValue(id, out var console))
            return Task.FromResult(console);

        // As the real services answer: the untagged name and the tag for a VM they hold, and the retry
        // error with an unknown activity for one they don't.
        var vm = Lookup(id);

        return Task.FromResult(vm is null
            ? new VmConsole
            {
                Error = "The console is temporarily unavailable. Retrying.",
                Activity = new VmActivity { Kind = VmActivityKind.Unknown }
            }
            : new VmConsole
            {
                Id = vm.Id,
                Name = vm.Name.Untagged(),
                IsolationId = vm.Name.Tag(),
                Url = "",
                State = vm.State
            });
    }, id);

    public Task<Vm> Answer(string id, VmAnswer answer) =>
        Record(nameof(Answer), () => Task.FromResult(Copy(Require(id))), id, answer);

    public Task<VmOptions> GetVmIsoOptions(string key) => Record(nameof(GetVmIsoOptions), () =>
        Task.FromResult(new VmOptions { Iso = _isos.TryGetValue(key ?? "", out var isos) ? isos : [], Net = [] }), key);

    public Task<VmOptions> GetAllIsoOptions() => Record(nameof(GetAllIsoOptions), () =>
        Task.FromResult(new VmOptions { Iso = [.. _isos.Values.SelectMany(x => x).Distinct()], Net = [] }));

    /// <summary>A hypervisor with no hosts: no test yet arranges capacity.</summary>
    /// <summary>
    /// One fixed node. The API caches these figures for every test on the host, so they never change.
    /// </summary>
    public Task<HypervisorCapacity> GetCapacity() => Record(nameof(GetCapacity), () =>
        Task.FromResult(new HypervisorCapacity
        {
            Provider = "fake",
            AsOf = DateTimeOffset.UtcNow,
            Nodes = [new HypervisorCapacityNode
            {
                Id = CapacityNodeId,
                Name = CapacityNodeId,
                Group = CapacityNodeId,
                Available = true,
                MemoryTotalMb = 65536,
                MemoryUsedMb = 16384,
                CpuCores = 16
            }],
            Groups = [new HypervisorCapacityGroup { Id = CapacityNodeId, Name = CapacityNodeId }]
        }));

    /// <summary>The id, name and group of the one node <see cref="GetCapacity"/> reports.</summary>
    public const string CapacityNodeId = "fake-host";

    public Task<TemplateSourceOptions> GetTemplateSourceOptions() => Record(nameof(GetTemplateSourceOptions), () =>
        Task.FromResult(new TemplateSourceOptions
        {
            Field = Flavor == HypervisorFlavor.Proxmox ? "template" : "disks",
            Sources = TemplateSources
        }));

    public Task<VmOptions> GetVmNetOptions(string key) => Record(nameof(GetVmNetOptions), () =>
        Task.FromResult(new VmOptions { Iso = [], Net = _nets.TryGetValue(key ?? "", out var nets) ? nets : [] }), key);

    public Task ReloadHost(string host) => Record(nameof(ReloadHost), () => Task.CompletedTask, host);

    public string GetIsoStorePath(string scopeId, string fileName) => Flavor == HypervisorFlavor.Proxmox
        ? ProxmoxIsoNaming.Encode(scopeId, fileName, Options.IsoScopeSeparator)
        : $"{SanitizeDatastoreSegment(scopeId)}/{SanitizeIsoFilename(fileName)}";

    public IReadOnlyList<string> GetIsoStorePathCandidates(string scopeId, string fileName)
    {
        string current = GetIsoStorePath(scopeId, fileName);

        if (Flavor != HypervisorFlavor.Proxmox)
            return [current];

        string legacy = ProxmoxIsoNaming.EncodeLegacy(scopeId, fileName);

        return string.Equals(current, legacy, StringComparison.Ordinal) ? [current] : [current, legacy];
    }

    public string GetIsoDatastorePath(string scopeId, string fileName) => Flavor == HypervisorFlavor.Proxmox
        ? ProxmoxIsoNaming.BuildDatastorePath(Options.IsoStore, scopeId, fileName)
        : $"{Options.IsoStore.TrimEnd('/')}/{GetIsoStorePath(scopeId, fileName)}";

    public Task<string> UploadFileToDatastore(string datastorePath, string localFilePath) =>
        Record(nameof(UploadFileToDatastore), () =>
        {
            // Read now: the caller deletes the staged file once the upload returns.
            _uploads[datastorePath] = File.ReadAllBytes(localFilePath);
            return Task.FromResult(datastorePath);
        }, datastorePath, localFilePath);

    /// <summary>The bytes the staged file held when it was handed to the datastore at <paramref name="datastorePath"/>.</summary>
    public byte[] UploadedTo(string datastorePath) => _uploads.TryGetValue(datastorePath, out var bytes) ? bytes : null;

    public Task DeleteFileFromDatastore(string datastorePath) =>
        Record(nameof(DeleteFileFromDatastore), () => Task.CompletedTask, datastorePath);

    /// <summary>A copy of <c>VSphereHypervisorService.SanitizeDatastoreSegment</c>, which is private.</summary>
    internal static string SanitizeDatastoreSegment(string value)
    {
        var invalid = Path.GetInvalidPathChars();
        return string.Concat(value.Where(c => !invalid.Contains(c))).Replace(" ", "_");
    }

    /// <summary>A copy of <c>VSphereHypervisorService.SanitizeIsoFilename</c>, which is private.</summary>
    internal static string SanitizeIsoFilename(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(value.Replace(" ", "").Where(c => !invalid.Contains(c)));
    }

    internal static bool Mentions(object arg, string key) => arg switch
    {
        null => false,
        string s => s.Contains(key, StringComparison.Ordinal),
        VmTemplate t => (t.Name?.Contains(key) ?? false) || (t.IsolationTag?.Contains(key) ?? false)
            || (t.Id?.Contains(key) ?? false) || (t.Disks ?? []).Any(d => d.Path?.Contains(key) ?? false),
        DeploymentContext ctx => ctx.Id.Contains(key) || ctx.Templates.Any(t => Mentions(t, key)),
        VmOperation op => op.Id?.Contains(key) ?? false,
        Vm[] vms => vms.Any(v => (v.Name?.Contains(key) ?? false) || (v.Id?.Contains(key) ?? false)),
        _ => false
    };

    // The real services are async, so a failure comes back as a faulted task rather than a throw: a caller
    // that starts several calls before awaiting them still starts them all.
    private Task Record(string method, Func<Task> action, params object[] args)
    {
        try
        {
            return Fail(method, args) is { } exception ? Task.FromException(exception) : action();
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }

    private Task<T> Record<T>(string method, Func<Task<T>> action, params object[] args)
    {
        try
        {
            return Fail(method, args) is { } exception ? Task.FromException<T>(exception) : action();
        }
        catch (Exception exception)
        {
            return Task.FromException<T>(exception);
        }
    }

    /// <summary>Logs the call, and returns the failure injected for it, if any.</summary>
    private Exception Fail(string method, object[] args)
    {
        _calls.Enqueue(new HypervisorCall(method, args));

        foreach (var ((failMethod, key), exception) in _failures)
        {
            if (failMethod == method && args.Any(arg => Mentions(arg, key)))
                return exception;
        }

        return null;
    }

    private Vm DeployOne(VmTemplate template)
    {
        string name = TaggedName(template);
        var existing = _vms.Values.FirstOrDefault(v => v.Name == name);

        if (existing is not null)
            return existing;

        var vm = new Vm
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            Status = "deployed",
            State = template.AutoStart ? VmPowerState.Running : VmPowerState.Off,
            HypervisorType = Options.HypervisorType
        };
        _vms[vm.Id] = vm;

        return vm;
    }

    private static string TaggedName(VmTemplate template) =>
        template.Name.Contains('#') ? template.Name : $"{template.Name}#{template.IsolationTag}";

    private Vm Lookup(string id) =>
        id is null ? null : _vms.TryGetValue(id, out var vm) ? vm : _vms.Values.FirstOrDefault(v => v.Name == id);

    /// <summary>
    /// A VM an operation acts on. The real services' <c>GetVmContext</c> throws
    /// <c>InvalidOperationException("ResourceNotFound")</c> for an id or name they do not hold; only
    /// <c>Load</c> answers null.
    /// </summary>
    private Vm Require(string id) => Lookup(id) ?? throw new InvalidOperationException("ResourceNotFound");

    private IEnumerable<Vm> Matching(string target) =>
        [.. _vms.Values.Where(v => v.Name.Contains(target ?? "\0", StringComparison.Ordinal))];

    private Vm SetState(string id, VmPowerState state)
    {
        var vm = Require(id);
        vm.State = state;

        return Copy(vm);
    }

    private static Vm Copy(Vm vm, string status = null) => vm is null ? null : new Vm
    {
        Id = vm.Id,
        Name = vm.Name,
        Host = vm.Host,
        Path = vm.Path,
        Status = status ?? vm.Status,
        State = vm.State,
        HypervisorType = vm.HypervisorType,
        Question = vm.Question,
        Task = vm.Task
    };
}
