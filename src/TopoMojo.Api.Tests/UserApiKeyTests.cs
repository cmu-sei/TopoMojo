// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using TopoMojo.Api.Data;
using TopoMojo.Api.Extensions;
using TopoMojo.Api.Services;
using TopoMojo.Api.Tests.Support;
using Xunit;

namespace TopoMojo.Api.Tests;

/// <summary>
/// API keys are 24 random bytes, base64 encoded with '+' and '/' mapped to '_'. Only the
/// SHA-256 hash of the key is stored, and a key resolves by hashing what the caller presents.
/// </summary>
public sealed class UserApiKeyTests(DatabaseFixture database) : DatabaseTestBase(database)
{
    private const string UserId = "user1";

    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await Seed(new User { Id = UserId, Name = "User One" });
    }

    public override async ValueTask DisposeAsync()
    {
        _cache.Dispose();
        await base.DisposeAsync();
    }

    private UserService NewService() => new(
        NullLogger<WorkspaceService>.Instance,
        null,
        new CoreOptions(),
        new UserStore(Db),
        _cache
    );

    [Fact]
    public async Task NewKeyIsUrlSafeAndOnlyItsHashIsStored()
    {
        var result = await NewService().CreateApiKey(UserId, "client");

        Assert.Matches("^[A-Za-z0-9_]{32}$", result.Value);

        var stored = Assert.Single(Db.ApiKeys.Where(k => k.UserId == UserId));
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
    public async Task StoredLegacyKeyStillResolves()
    {
        // a key and its stored hash as earlier versions wrote them, fixed so that a change to
        // how presented keys are hashed or looked up fails this test instead of breaking keys
        const string legacy = "SqJGB3Q9KvnLaYBgbLghWbXMtvzikC_Q";
        const string storedHash = "247fb787035b022d7aab5079e2f7f70735928636ab138ec409a1df0894762af6";

        Db.ApiKeys.Add(new ApiKey
        {
            Id = Guid.NewGuid().ToString("n"),
            UserId = UserId,
            Name = "legacy",
            Hash = storedHash,
            WhenCreated = DateTimeOffset.UtcNow
        });
        await Db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var user = await NewService().ResolveApiKey(legacy);

        Assert.NotNull(user);
        Assert.Equal(UserId, user.Id);
    }
}
