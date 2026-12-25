using System;
using System.Diagnostics;
using System.Text; 
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Voxta.Modules.TCode.Models;

namespace Voxta.Modules.TCode.Helper {

    public class WsClient 
    {
        ClientWebSocket webSocket = new();
        // Proper logging on the client end: Console.WriteLine goes nowhere
        // useful in a Voxta module, so connection attempts, failures and state
        // transitions go through the injected ILogger. This is what tells a
        // wedged board (connect TIMEOUT) apart from a board that is up but not
        // listening (REFUSED) and from a network problem (UNREACHABLE) when
        // the device stops responding.
        readonly ILogger? _logger;
        ConnectState _lastState = ConnectState.Disconnected;
        uint _sendErrorCount = 0;
        DateTime _lastSendErrorLog = DateTime.MinValue;
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
        public event EventHandler<ConnectionEventArgs> ConnectedStateChange;
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
        Task? receiveTask;
        // ClientWebSocket forbids concurrent SendAsync calls. The TCode update
        // loop fires every ~10ms, so serialize sends and drop a frame when the
        // previous one is still in flight (a stale TCode is worthless anyway).
        readonly SemaphoreSlim _sendLock = new(1, 1);
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
        public WsClient(ILogger? logger = null)
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
        {
            _logger = logger;
            webSocket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        }
        public void ConnectionChange(ConnectState state)
        {
            if (_lastState != state)
            {
                _logger?.LogInformation("WsClient: state {old} -> {new}", _lastState, state);
                _lastState = state;
            }
            var args = new ConnectionEventArgs
            {
                Type = ConnectionType.WebSocket,
                State = state
            };

            ConnectedStateChange?.Invoke(this, args);
        }

        public bool IsConnected()
        {
            return webSocket.State == WebSocketState.Open ;
        }

        public async Task Connect(string address, int port)
        {
            if(IsConnected())
                return;
            ConnectionChange(ConnectState.Connecting);
            // The fresh socket replaces the field-initialized one, so re-apply
            // the keep-alive here. Without pings, a powered-off device is never
            // detected: ReceiveAsync hangs, State stays Open, no event fires.
            webSocket = new();
            webSocket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
            var uri = $"ws://{address}:{port}/ws";
            var sw = Stopwatch.StartNew();
            _logger?.LogInformation("WsClient: connecting to {uri}", uri);
            try
            {
                // Bound the handshake. With CancellationToken.None a stalled
                // TCP connect can hang for minutes; meanwhile the state stays
                // "Connecting" and ConnectionHandler.Connect() refuses every
                // later attempt, so the device can never be reached again.
                using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await webSocket.ConnectAsync(new Uri(uri), connectCts.Token);

                sw.Stop();
                _logger?.LogInformation("WsClient: connected to {uri} in {ms} ms", uri, sw.ElapsedMilliseconds);

                // Start receiving messages in a separate task
                receiveTask = ReceiveMessages();

                // Send initial message
                SendTCode("D1");
            }
            catch (OperationCanceledException)
            {
                // Handshake exceeded the 10s bound: the board's TCP stack is
                // most likely wedged (powered but not answering). This is the
                // signature of the "network dead until power-cycle" failure.
                sw.Stop();
                _logger?.LogError("WsClient: connect to {uri} TIMED OUT after {ms} ms - device not answering (wedged TCP stack?)", uri, sw.ElapsedMilliseconds);
                // The half-open socket must not linger: dispose it so the next
                // attempt starts from a clean state.
                try { webSocket.Dispose(); } catch { /* best effort */ }
                ConnectionChange(ConnectState.Disconnected);
            }
            catch (Exception ex)
            {
                sw.Stop();
                _logger?.LogError(ex, "WsClient: connect to {uri} FAILED after {ms} ms (refused/unreachable)", uri, sw.ElapsedMilliseconds);
                // The half-open socket must not linger: dispose it so the next
                // attempt starts from a clean state.
                try { webSocket.Dispose(); } catch { /* best effort */ }
                ConnectionChange(ConnectState.Disconnected);
            }
        }

        public void SendTCode(string message)
        {
            Send(message + '\n');
        }

        public async Task Disconnect()
        {
            ConnectionChange(ConnectState.Disconnecting);
            try
            {
                await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The socket may already be dead (e.g. device powered off); nothing to close gracefully.
                _logger?.LogWarning(ex, "WsClient: close error (socket may already be dead)");
            }
        }

        async void Send(string message)
        {
            // Drop the frame instead of queueing: TCode values are superseded
            // every 10ms, and piling up sends is what flooded the device's
            // websocket queue and killed the connection with error 1007.
            if (!await _sendLock.WaitAsync(TimeSpan.FromMilliseconds(50)))
                return;
            try
            {
                await SendMessage(webSocket, message);
            }
            catch (Exception ex)
            {
                // async void: an unhandled exception here would crash the process.
                // Rate-limit: sends fire ~100/s, so log the first failure and
                // then at most one summary line every 5 seconds.
                _sendErrorCount++;
                var now = DateTime.UtcNow;
                if (now - _lastSendErrorLog >= TimeSpan.FromSeconds(5))
                {
                    _lastSendErrorLog = now;
                    _logger?.LogWarning(ex, "WsClient: send failed ({count} total) - connection likely dead", _sendErrorCount);
                }
                // A failed send means the connection is gone; surface the state
                // change so the chat learns the device is no longer reachable.
                if (!IsConnected())
                    ConnectionChange(ConnectState.Disconnected);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        async Task ReceiveMessages()
        {
            byte[] buffer = new byte[1024];
            StringBuilder builderCache = new();
            while (webSocket.State == WebSocketState.Open)
            {
                try
                {
                    WebSocketReceiveResult result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                    
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                        break;
                    }

                    string message = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    _logger?.LogDebug("WsClient: received {message}", message);
                    builderCache.Append(message);
                    if(message.EndsWith('\n') || (message.StartsWith('{') && message.Contains("TCode")))
                    {
                        string response = builderCache.ToString();
                        if(response.Contains("TCode"))
                        {
                            _logger?.LogInformation("WsClient: TCode handshake response received: {response}", response);
                            ConnectionChange(ConnectState.Connected);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "WsClient: receive error - socket closed");
                    break;
                }
            }
            ConnectionChange(ConnectState.Disconnected);
        }

        async Task SendMessage(ClientWebSocket webSocket, string message)
        {
            if (webSocket.State != WebSocketState.Open)
            {
                _logger?.LogDebug("WsClient: WebSocket was not open when sending the message: '{message}'", message);
                return;
            }

            byte[] buffer = Encoding.UTF8.GetBytes(message);
            await webSocket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Text, true, CancellationToken.None);
            //Console.WriteLine($"Sent: {message}");
        }
    }

}