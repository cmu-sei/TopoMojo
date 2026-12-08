// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using TopoMojo.Api.Data;
using TopoMojo.Api.Extensions;
using TopoMojo.Api.Services;
using Xunit;

namespace TopoMojo.Api.Tests;

/// <summary>
/// API keys are 24 random bytes, base64 encoded with '+' and '/' mapped to '_'. Only the
/// SHA-256 hash of the key is stored, and a key resolves by hashing what the caller presents.
/// </summary>
public sealed partial class UserApiKeyTests : IDisposable
{
    private const string UserId = "user1";

    private readonly TopoMojoDbContextInMemory _db = new(
        new DbContextOptionsBuilder<TopoMojoDbContextInMemory>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options
    );

    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public UserApiKeyTests()
    {
        _db.Users.Add(new User { Id = UserId, Name = "User One" });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _cache.Dispose();
        _db.Dispose();
    }

    private UserService NewService() => new(
        NullLogger<WorkspaceService>.Instance,
        null,
        new CoreOptions(),
        new UserStore(_db),
        _cache
    );

    [GeneratedRegex("^[A-Za-z0-9_]{32}$")]
    private static partial Regex KeyFormat();

    [Fact]
    public async Task NewKeyIsUrlSafeAndOnlyItsHashIsStored()
    {
        var result = await NewService().CreateApiKey(UserId, "client");

        Assert.Matches(KeyFormat(), result.Value);

        var stored = Assert.Single(_db.ApiKeys.Where(k => k.UserId == UserId));
        Assert.Equal(result.Value.ToSha256(), stored.Hash);
        Assert.NotEqual(result.Value, stored.Hash);
        Assert.Equal("client", stored.Name);
    }

    [Fact]
    public async Task NewKeyResolvesToItsUser()
    {
        var svc = NewService();
        var result = await svc.CreateApiKey(UserId, "client");

        var user = await svc.ResolveApiKey(result.Value);

        Assert.NotNull(user);
        Assert.Equal(UserId, user.Id);
    }

    [Fact]
    public async Task NewKeysDiffer()
    {
        var svc = NewService();
        var a = await svc.CreateApiKey(UserId, "a");
        var b = await svc.CreateApiKey(UserId, "b");

        Assert.NotEqual(a.Value, b.Value);
    }

    [Fact]
    public async Task KeyMadeByTheOldGeneratorStillResolves()
    {
        // how CreateApiKey made keys before it used RandomNumberGenerator
        var buffer = new byte[24];
        new Random().NextBytes(buffer);
        string legacy = Convert.ToBase64String(buffer).Replace('/', '_').Replace('+', '_');

        _db.ApiKeys.Add(new ApiKey
        {
            Id = Guid.NewGuid().ToString("n"),
            UserId = UserId,
            Name = "legacy",
            Hash = legacy.ToSha256(),
            WhenCreated = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var user = await NewService().ResolveApiKey(legacy);

        Assert.NotNull(user);
        Assert.Equal(UserId, user.Id);
    }
}
