// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace TopoMojo.Api.Tests.Support;

/// <summary>
/// Counts each test's requests still running on the server, so a test's teardown can wait for them
/// before its database is released.
/// </summary>
/// <remarks>
/// A hub connection is one request that lasts as long as the socket. Its client's <c>DisposeAsync</c>
/// returns once the socket is closed, while the server goes on to run <c>OnDisconnectedAsync</c> on a hub
/// whose context is resolved for the test's session. Released first, that session names no database and
/// the disconnect fails in the host's log. The count starts when the request enters the pipeline, before
/// the client can see a response or a handshake, and ends when the pipeline (the hub's disconnect and the
/// connection's disposal included) has returned.
/// </remarks>
public sealed class SessionRequestRecorder
{
    private readonly ConcurrentDictionary<string, int> _running = new();

    internal void Started(string session) => _running.AddOrUpdate(session, 1, (_, count) => count + 1);

    internal void Finished(string session) => _running.AddOrUpdate(session, 0, (_, count) => count - 1);

    /// <summary>The requests sent under <paramref name="session"/> that the server is still running.</summary>
    public int Running(string session) => _running.TryGetValue(session, out int count) ? count : 0;

    /// <summary>Waits until the server has finished every request sent under <paramref name="session"/>.</summary>
    public async Task WhenClosed(string session, CancellationToken ct)
    {
        await Waits.Until(() => Task.FromResult(Running(session) <= 0), $"the requests of session {session} to finish", ct);

        _running.TryRemove(session, out _);
    }
}

/// <summary>Puts the <see cref="SessionRequestRecorder"/> count in front of the application's whole pipeline.</summary>
internal sealed class SessionRequestCounter(SessionRequestRecorder recorder) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, pipeline) =>
        {
            string session = context.Request.Headers[TestDatabaseScope.HeaderName].ToString();

            if (string.IsNullOrEmpty(session))
            {
                await pipeline(context);
                return;
            }

            recorder.Started(session);

            try
            {
                await pipeline(context);
            }
            finally
            {
                recorder.Finished(session);
            }
        });

        next(app);
    };
}
