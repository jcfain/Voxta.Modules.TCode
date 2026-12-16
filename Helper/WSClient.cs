using System;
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
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
        public event EventHandler<ConnectionEventArgs> ConnectedStateChange;
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
        Task? receiveTask;
        // ClientWebSocket forbids concurrent SendAsync calls. The TCode update
        // loop fires every ~10ms, so serialize sends and drop a frame when the
        // previous one is still in flight (a stale TCode is worthless anyway).
        readonly SemaphoreSlim _sendLock = new(1, 1);
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
        public WsClient()
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
        {
            webSocket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        }
        public void ConnectionChange(ConnectState state)
        {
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
            // var uri = "";
            // if(port == 80)
            //     uri = $"ws://{address}/ws";
            //  else
            webSocket = new();
            // The fresh socket replaces the field-initialized one, so re-apply
            // the keep-alive here. Without pings, a powered-off device is never
            // detected: ReceiveAsync hangs, State stays Open, no event fires.
            webSocket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
            var uri = $"ws://{address}:{port}/ws";
            try
            {
                // using (webSocket)
                // {
                    // Optional: Set headers if needed
                    // webSocket.Options.AddSubProtocol("my-protocol");
                    await webSocket.ConnectAsync(new Uri(uri), CancellationToken.None);
                // }

                // Start receiving messages in a separate task
                receiveTask = ReceiveMessages();

                // Send initial message
                SendTCode("D1");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"WsClient: Websocket connection Error: {ex.Message} {uri}");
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
                Console.WriteLine($"WsClient: Close error: {ex.Message}");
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
                Console.WriteLine($"WsClient: Send error: {ex.Message}");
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
                    Console.WriteLine($"Received: {message}");
                    builderCache.Append(message);
                    if(message.EndsWith('\n') || (message.StartsWith('{') && message.Contains("TCode")))// TODO: add proper json parsing for websocket
                    {
                        string response = builderCache.ToString();
                        if(response.Contains("TCode"))
                        {
                            Console.WriteLine($"TCode connected: {response}");
                            ConnectionChange(ConnectState.Connected);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Receive error: {ex.Message}");
                    break;
                }
            }
            ConnectionChange(ConnectState.Disconnected);
        }

        static async Task SendMessage(ClientWebSocket webSocket, string message)
        {
            if (webSocket.State != WebSocketState.Open)
            {
                Console.WriteLine("WebSocket was not open when sending the message: '{message}'", message);
                return;
            }

            byte[] buffer = Encoding.UTF8.GetBytes(message);
            await webSocket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Text, true, CancellationToken.None);
            //Console.WriteLine($"Sent: {message}");
        }
    }

}