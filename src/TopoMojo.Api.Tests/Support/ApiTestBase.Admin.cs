// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a 3 Clause BSD-style license. See LICENSE.md in the project root for license information.

#nullable disable

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using TopoMojo.Api.Models;

namespace TopoMojo.Api.Tests.Support;

public abstract partial class ApiTestBase
{
    /// <summary>
    /// A SignalR connection to <c>/hub</c> over a real WebSocket to this host's <c>TestServer</c>, sending
    /// this test's session header and <paramref name="headers"/> on the upgrade request.
    /// <paramref name="query"/> (for example <c>?access_token=&lt;ticket&gt;</c>) goes on the url, as the
    /// browser client sends its ticket. Not started; dispose it with <c>await using</c> (teardown disposes it too, and waits for the server to finish the disconnect).
    /// </summary>
    /// <remarks>
    /// WebSockets only, negotiation skipped: under long polling a hub call runs outside any request,
    /// where no session header can pick the test's database, and a negotiate request would spend a
    /// one-time ticket before the socket is opened.
    /// </remarks>
    protected HubConnection HubConnectionFor(string query, params (string Name, string Value)[] headers)
    {
        var server = Factory.Server;

        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "hub" + query), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, ct) =>
                {
                    var client = server.CreateWebSocketClient();
                    client.ConfigureRequest = request =>
                    {
                        request.Headers[TestDatabaseScope.HeaderName] = SessionId;

                        foreach (var (name, value) in headers)
                            request.Headers[name] = value;
                    };

                    return await client.ConnectAsync(context.Uri, ct);
                };
            })
            .Build();

        _hubConnections.Add(connection);

        return connection;
    }

    private readonly System.Collections.Generic.List<HubConnection> _hubConnections = [];

    /// <summary>
    /// Closes this test's hub connections and waits for the server to finish every request of this test,
    /// their disconnects included, so none runs after the test's database is released.
    /// </summary>
    private async Task CloseHubConnections()
    {
        foreach (var connection in _hubConnections)
            await connection.DisposeAsync();

        await Factory.SessionRequests.WhenClosed(SessionId, Ct);
    }

    /// <summary>A one-time ticket issued to <paramref name="actor"/> by <c>GET api/user/ticket</c>.</summary>
    protected async Task<string> TicketFor(TestActor actor)
    {
        var result = await Read<OneTimeTicketResult>(await Client(actor).GetAsync("api/user/ticket", Ct));

        return result.Ticket;
    }
}
