// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Concurrent;
using TopoMojo.Api.Services;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// <see cref="FileUploadMonitor"/>'s progress bookkeeping without its cleanup loop.
/// </summary>
/// <remarks>
/// The application's monitor starts a loop from its constructor that nothing can stop, so a test host
/// would leak one per factory. This keeps the same answers (the first update registers a key at 0, later
/// updates record the progress, an unknown key reads -1) and drops the two-minute expiry.
/// </remarks>
public sealed class TestFileUploadMonitor : IFileUploadMonitor
{
    private readonly ConcurrentDictionary<string, FileProgress> _monitor = new();

    public void Update(string key, int progress)
    {
        _monitor.AddOrUpdate(
            key,
            _ => new FileProgress { Key = key, Progress = 0, Start = DateTimeOffset.UtcNow },
            (_, value) =>
            {
                value.Progress = progress;
                value.Stop = DateTimeOffset.UtcNow;
                return value;
            });
    }

    public FileProgress Check(string key) =>
        _monitor.TryGetValue(key, out var value) ? value : new FileProgress { Key = key, Progress = -1 };
}
