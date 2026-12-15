// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using TopoMojo.Api.Data;
using Xunit;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// A test that drives TopoMojo over HTTP: the real routes, policies, handlers and claims transformation,
/// over a database no other test can see.
/// </summary>
/// <remarks>
/// A request runs in its own scope with its own context, so what a test reads through <c>Db</c> after
/// acting comes from a change tracker that never saw the write. Re-read through <c>NewContext()</c> or
/// <c>ReadBack</c>.
/// </remarks>
public abstract partial class ApiTestBase(DatabaseFixture fixture, TopoMojoAppFactory factory)
    : ApiTestBase<TopoMojoDbContextPostgreSQL>(fixture, factory)
{
    /// <summary>How TopoMojo writes JSON: camel case, enums as camel-case strings.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly System.Collections.Generic.List<HttpClient> _extraClients = [];

    protected TopoMojoAppFactory Factory { get; } = factory;

    protected DatabaseFixture Fixture { get; } = fixture;

    /// <summary>The hypervisor this test's host reaches. Assert on a key the test owns.</summary>
    protected FakeHypervisor Hypervisor => Factory.Hypervisor;

    /// <summary>A caller whose user row and memberships go into this test's database.</summary>
    protected TestActorBuilder Actor() => new(Db);

    /// <summary>
    /// A client carrying <paramref name="actor"/>'s bearer token. The shared client sends the id as a dashed
    /// lowercase Guid, so an actor seeded with any other id needs a client built by hand.
    /// </summary>
    protected HttpClient Client(TestActor actor)
    {
        if (!Guid.TryParse(actor.Id, out var id) || id.ToString() != actor.Id)
            throw new ArgumentException(
                $"Client(actor) can only sign in an actor whose id is a dashed lowercase Guid, not '{actor.Id}'.", nameof(actor));

        return ClientFor(id, actor.Name);
    }

    /// <summary>
    /// A fresh client carrying only this test's session header: no token, no cookies kept. Add the
    /// credential the test is about (an API key, a ticket, a cookie, IdP claims).
    /// </summary>
    protected HttpClient NewClient(bool handleCookies = false)
    {
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = handleCookies });
        client.DefaultRequestHeaders.Add(TestSessions.HeaderName, SessionId);
        _extraClients.Add(client);

        return client;
    }

    /// <summary>A client presenting <paramref name="key"/> in the <c>x-api-key</c> header.</summary>
    protected HttpClient ApiKeyClient(string key)
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Add("x-api-key", key);

        return client;
    }

    /// <summary>A client whose bearer token carries only the given identity-provider claims, as <c>type=value</c>.</summary>
    protected HttpClient TokenClient(params string[] claims)
    {
        var client = NewClient();

        foreach (string claim in claims)
            client.DefaultRequestHeaders.Add(TestAuthHandler.ClaimHeader, claim);

        return client;
    }

    /// <summary>
    /// Asserts TopoMojo's error body, <c>{"message":"..."}</c> (<c>JsonExceptionMiddleware</c>), with
    /// <paramref name="status"/> and <paramref name="message"/>.
    /// </summary>
    protected static async Task AssertError(HttpStatusCode status, string message, HttpResponseMessage response)
    {
        await AssertStatus(status, response);

        var body = await response.Content.ReadFromJsonAsync<ErrorBody>(Json, Ct);
        Assert.Equal(message, body?.Message);
    }

    /// <summary>
    /// Asserts a validation problem (the validators' and <c>ValidationProblem()</c>'s 400) naming
    /// <paramref name="key"/> with <paramref name="message"/>.
    /// </summary>
    protected static async Task AssertValidationProblem(string key, string message, HttpResponseMessage response)
    {
        await AssertStatus(HttpStatusCode.BadRequest, response);

        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Json, Ct);
        Assert.NotNull(problem);
        Assert.True(problem.Errors.TryGetValue(key, out var messages), $"No error for '{key}': {string.Join(", ", problem.Errors.Keys)}");
        Assert.Contains(message, messages);
    }

    /// <summary>
    /// A digest of every row in this test's database, table by table. Two equal digests mean nothing was
    /// written in between.
    /// </summary>
    protected async Task<string> DatabaseDigest()
    {
        await using var db = NewContext();
        var tables = db.Model.GetEntityTypes()
            .Select(e => e.GetTableName())
            .Where(t => t is not null)
            .Distinct()
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToArray();

        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(Ct);
        var digest = new System.Text.StringBuilder();

        foreach (string table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT count(*) || ':' || coalesce(md5(string_agg(t::text, '|' ORDER BY t::text)), '') FROM \"{table}\" t";
            digest.Append(table).Append('=').Append(await command.ExecuteScalarAsync(Ct)).Append('\n');
        }

        return digest.ToString();
    }

    /// <summary>
    /// A near miss: sends <paramref name="request"/> and asserts it was refused with
    /// <paramref name="status"/> (and TopoMojo's <c>{"message"}</c> body when <paramref name="message"/> is
    /// given), that no row of this test's database changed, and that the hypervisor saw no call mentioning
    /// any of <paramref name="hypervisorKeys"/> (the ids the test owns: a workspace, a gamespace, a VM).
    /// </summary>
    protected async Task<HttpResponseMessage> AssertRefused(
        HttpStatusCode status,
        string message,
        Func<Task<HttpResponseMessage>> request,
        params string[] hypervisorKeys)
    {
        string before = await DatabaseDigest();
        var calls = hypervisorKeys.ToDictionary(k => k, k => Hypervisor.CallsMentioning(k).Length);

        var response = await request();

        if (message is null)
            await AssertStatus(status, response);
        else
            await AssertError(status, message, response);

        Assert.Equal(before, await DatabaseDigest());

        foreach (var (key, count) in calls)
            Assert.True(
                Hypervisor.CallsMentioning(key).Length == count,
                $"The hypervisor was called about {key}: {string.Join(", ", Hypervisor.CallsMentioning(key).Skip(count).Select(c => c.Method))}");

        return response;
    }

    /// <summary>
    /// A near miss refused by <c>Forbid()</c>: 403, empty body, nothing written, and no hypervisor call
    /// mentioning <paramref name="hypervisorKeys"/>.
    /// </summary>
    protected async Task<HttpResponseMessage> AssertForbidden(Func<Task<HttpResponseMessage>> request, params string[] hypervisorKeys)
    {
        var response = await AssertRefused(HttpStatusCode.Forbidden, null, request, hypervisorKeys);
        Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));

        return response;
    }

    /// <summary>Reads a success body the way TopoMojo writes it.</summary>
    protected static Task<T> Read<T>(HttpResponseMessage response) => ReadAsync<T>(response, Json);

    /// <summary>A JSON body as TopoMojo's controllers read it.</summary>
    protected static JsonContent Body<T>(T value) => JsonContent.Create(value, options: Json);

    /// <summary>The <c>Set-Cookie</c> value for the MKS cookie, if the response set one.</summary>
    protected static string MksCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(v => v.StartsWith("topomojo.mks=", StringComparison.Ordinal))
            : null;

    public override async ValueTask DisposeAsync()
    {
        foreach (var client in _extraClients)
            client.Dispose();

        await base.DisposeAsync();
    }

    private sealed record ErrorBody(string Message);
}
