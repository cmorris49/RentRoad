using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace RentRoad.Tests;

/// <summary>Exercises the official JSON hub wire protocol with built-in .NET WebSockets, without installing a browser or .NET SignalR client.</summary>
internal sealed class MessagingProtocolClient : IAsyncDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> invocations = new();
    private readonly Channel<JsonElement> events = Channel.CreateUnbounded<JsonElement>();
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task receiving = Task.CompletedTask;
    private int sequence;
    public string? CloseError { get; private set; }

    /// <summary>Negotiates through the authenticated HTTP endpoint and completes a real JSON WebSocket handshake.</summary>
    public static async Task<MessagingProtocolClient> ConnectAsync(HttpClient client, CookieContainer cookies, Uri address)
    {
        using var response = await client.PostAsync("/hubs/messages/negotiate?negotiateVersion=1", null);
        response.EnsureSuccessStatusCode();
        using var negotiation = await response.Content.ReadFromJsonAsync<JsonDocument>();
        var token = negotiation!.RootElement.GetProperty("connectionToken").GetString();
        var connection = new MessagingProtocolClient();
        connection.socket.Options.Cookies = cookies;
        connection.socket.Options.SetRequestHeader("Origin", address.GetLeftPart(UriPartial.Authority));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await connection.socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/hubs/messages", Query = "id=" + Uri.EscapeDataString(token!) }.Uri, timeout.Token);
        connection.receiving = connection.ReceiveAsync();
        await connection.SendAsync(new { protocol = "json", version = 1 });
        await connection.connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return connection;
    }

    /// <summary>Invokes only an explicit hub target and correlates its completion independently of asynchronous events.</summary>
    public async Task<JsonElement> InvokeAsync(string target, params object[] arguments)
    {
        var id = Interlocked.Increment(ref sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        invocations[id] = completion;
        await SendAsync(new { type = 1, invocationId = id, target, arguments });
        return await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Reads the next unsolicited event with a bounded wait that never cancels the underlying WebSocket receive operation.</summary>
    public async Task<JsonElement> NextEventAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await events.Reader.ReadAsync(timeout.Token);
    }

    /// <summary>Checks event absence through a queue timeout without aborting a healthy connection.</summary>
    public async Task<bool> HasEventAsync(int milliseconds = 200)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(milliseconds));
        try { return await events.Reader.WaitToReadAsync(timeout.Token); }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Observes actual server-side connection closure without initiating a client cancellation.</summary>
    public Task WaitForDisconnectAsync() => receiving.WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>Sends a protocol value and record separator as one complete UTF-8 WebSocket message.</summary>
    private Task SendAsync<T>(T value) => socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value) + '\u001e')),
        WebSocketMessageType.Text, true, lifetime.Token);

    /// <summary>Demultiplexes handshake, completions, pings and events while preserving coalesced/fragmented protocol records.</summary>
    private async Task ReceiveAsync()
    {
        var buffer = new byte[8192]; var pending = new List<byte>();
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), lifetime.Token);
                if (received.MessageType == WebSocketMessageType.Close) break;
                pending.AddRange(buffer.Take(received.Count));
                int boundary;
                while ((boundary = pending.IndexOf(0x1e)) >= 0)
                {
                    using var document = JsonDocument.Parse(pending.Take(boundary).ToArray());
                    pending.RemoveRange(0, boundary + 1);
                    var message = document.RootElement.Clone();
                    if (!message.TryGetProperty("type", out var type))
                    {
                        if (message.TryGetProperty("error", out var error)) connected.TrySetException(new InvalidOperationException(error.GetString()));
                        else connected.TrySetResult();
                    }
                    else if (type.GetInt32() == 3 && invocations.TryRemove(message.GetProperty("invocationId").GetString()!, out var completion)) completion.TrySetResult(message);
                    else if (type.GetInt32() == 1) events.Writer.TryWrite(message);
                    else if (type.GetInt32() == 7 && message.TryGetProperty("error", out var close)) CloseError = close.GetString();
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException) { }
        finally
        {
            events.Writer.TryComplete();
            connected.TrySetException(new IOException("The isolated hub connection closed before its handshake completed."));
            foreach (var completion in invocations.Values) completion.TrySetException(new IOException("The isolated hub connection closed."));
        }
    }

    /// <summary>Aborts only this test socket and awaits its receive loop so no background connection survives the test.</summary>
    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel(); socket.Abort();
        await receiving;
        socket.Dispose(); lifetime.Dispose();
    }
}
