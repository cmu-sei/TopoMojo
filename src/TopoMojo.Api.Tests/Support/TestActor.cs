// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TopoMojo.Api.Data;
using UserRole = TopoMojo.Api.Models.UserRole;

namespace TopoMojo.Api.Tests.Support;

/// <summary>A caller the test seeded: the user row the claims transformation will load.</summary>
public sealed record TestActor(string Id, string Name, UserRole Role, string Scope);

/// <summary>
/// Seeds the rows the real claims transformation and the real gates read for one caller: the user row
/// (role, scope, limits, IdP role, service account id) and the memberships (workspace workers, gamespace
/// players). A test never writes a membership row by hand.
/// </summary>
public sealed partial class TestActorBuilder(TopoMojoDbContext db)
{
    private readonly List<object> _rows = [];
    private string _id = Guid.NewGuid().ToString();
    private string _name = $"Actor {TestData.Short()}";
    private UserRole _role = UserRole.User;
    private UserRole? _idpRole;
    private string _scope = "";
    private int _workspaceLimit;
    private int _gamespaceLimit;
    private int _gamespaceMaxMinutes;
    private int _cleanupGrace;
    private string _serviceAccountClientId;
    private bool _registered = true;

    public TestActorBuilder WithId(string id)
    {
        _id = id;
        return this;
    }

    public TestActorBuilder WithName(string name)
    {
        _name = name;
        return this;
    }

    public TestActorBuilder WithRole(UserRole role)
    {
        _role = role;
        return this;
    }

    /// <summary>
    /// The role the identity provider last assigned (<c>User.LastIdpAssignedRole</c>). The claims
    /// transformation rewrites it from the token's roles claim on every request it does not answer from its
    /// cache, so a request without that claim sets it back to null: send the IdP roles claim
    /// (<c>X-Test-Json-Claim</c>) for the role to hold, and expect the write in a database digest.
    /// </summary>
    public TestActorBuilder WithIdpRole(UserRole role)
    {
        _idpRole = role;
        return this;
    }

    /// <summary>The user's audience scope, space-separated.</summary>
    public TestActorBuilder WithScope(string scope)
    {
        _scope = scope;
        return this;
    }

    public TestActorBuilder WithWorkspaceLimit(int limit)
    {
        _workspaceLimit = limit;
        return this;
    }

    public TestActorBuilder WithGamespaceLimit(int limit)
    {
        _gamespaceLimit = limit;
        return this;
    }

    public TestActorBuilder WithGamespaceMaxMinutes(int minutes)
    {
        _gamespaceMaxMinutes = minutes;
        return this;
    }

    public TestActorBuilder WithCleanupGraceMinutes(int minutes)
    {
        _cleanupGrace = minutes;
        return this;
    }

    public TestActorBuilder AsServiceAccount(string clientId)
    {
        _serviceAccountClientId = clientId;
        return this;
    }

    /// <summary>No user row: a caller signing in for the first time.</summary>
    public TestActorBuilder Unregistered()
    {
        _registered = false;
        return this;
    }

    /// <summary>A worker on <paramref name="workspaceId"/>, holding <paramref name="permission"/>.</summary>
    public TestActorBuilder WorkerOn(string workspaceId, Permission permission = Permission.Editor)
    {
        _rows.Add(new Worker { WorkspaceId = workspaceId, SubjectId = _id, SubjectName = _name, Permission = permission });
        return this;
    }

    /// <summary>A player in <paramref name="gamespaceId"/>, holding <paramref name="permission"/>.</summary>
    public TestActorBuilder PlayerOn(string gamespaceId, Permission permission = Permission.None)
    {
        _rows.Add(new Player { GamespaceId = gamespaceId, SubjectId = _id, SubjectName = _name, Permission = permission });
        return this;
    }

    public async Task<TestActor> SeedAsync(CancellationToken ct)
    {
        foreach (var row in _rows)
        {
            switch (row)
            {
                case Worker w:
                    w.SubjectId = _id;
                    w.SubjectName = _name;
                    break;
                case Player p:
                    p.SubjectId = _id;
                    p.SubjectName = _name;
                    break;
            }
        }

        if (_registered)
        {
            db.Users.Add(new User
            {
                Id = _id,
                Name = _name,
                Role = _role,
                LastIdpAssignedRole = _idpRole,
                Scope = _scope,
                WorkspaceLimit = _workspaceLimit,
                GamespaceLimit = _gamespaceLimit,
                GamespaceMaxMinutes = _gamespaceMaxMinutes,
                GamespaceCleanupGraceMinutes = _cleanupGrace,
                ServiceAccountClientId = _serviceAccountClientId,
                WhenCreated = DateTimeOffset.UtcNow
            });
        }

        db.AddRange(_rows);
        await db.SaveChangesAsync(ct);

        return new TestActor(_id, _name, _role, _scope);
    }
}
