using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Common.Internal.Logging;
using RT.Common;
using Server.Dme.Models;
using Server.Pipeline.Udp;
using vtortola.WebSockets;

namespace Horizon.Plugin.UYA.Dme
{
    public class DmeRelayWebsocketServer
    {

        // Packets are held for this long before being sent to websocket clients.
        public static readonly TimeSpan RelayDelay = TimeSpan.FromSeconds(90);
        public static ConcurrentQueue<(DateTime CapturedAt, String Json)> Outgoing = new ConcurrentQueue<(DateTime CapturedAt, String Json)>();
        public static ConcurrentDictionary<WebSocketClient, byte> websocketConnections = new ConcurrentDictionary<WebSocketClient, byte>();

        public static WebSocketListener Server = null;
        private Plugin plugin;

        private Task dequeueTask = null;

        public DmeRelayWebsocketServer(Plugin plugin)
        {
            this.plugin = plugin;

            int port = 8765;
            WebSocketListenerOptions options = new WebSocketListenerOptions();
            long ticksPerMs = 10000;
            long msSendTimeout = ticksPerMs * 30;
            options.WebSocketSendTimeout = new TimeSpan(msSendTimeout);
            Server = new WebSocketListener(new IPEndPoint(IPAddress.Any, port), options);
            Server.Standards.RegisterStandard(new WebSocketFactoryRfc6455());

            plugin.Log(InternalLogLevel.INFO, "PLUGIN:DME: Starting DmeRelay server ...");
            Server.StartAsync();
            plugin.Log(InternalLogLevel.INFO, "PLUGIN:DME: Accepting clients ...");

            dequeueTask = Task.Run(() => DequeueTask());

            AcceptWebSocketClients();
            plugin.Log(InternalLogLevel.INFO, "PLUGIN:DME: Accepting clients ...");


        }

         public void ParsePacket(String MsgType, ClientObject player, RT.Models.BaseScertMessage packet)
        {
            if (packet == null || player == null)
                return;
            var id = packet.Id;
            int DmeWorldId = player.DmeWorld.WorldId;
            int DmeSrc = player.DmeId;
            int DmeDst = -1;
            String data = null;

            if (id == RT_MSG_TYPE.RT_MSG_CLIENT_APP_BROADCAST)
            {
                //plugin.Log(InternalLogLevel.INFO, BaseMsg.ToString());
                data = packet.ToString().Split("Contents:")[1].Replace("-", "");
            }
            else if (id == RT_MSG_TYPE.RT_MSG_CLIENT_APP_SINGLE)
            {
                var msg = (RT.Models.RT_MSG_CLIENT_APP_SINGLE)packet;

                DmeDst = msg.TargetOrSource;

                data = BitConverter.ToString(msg.Payload).Replace("-", "");
            }
            else
            {
                return;
            }

            Relay(MsgType, DmeWorldId, DmeSrc, DmeDst, data);
        }

        private void Relay(string msgType, int dmeWorldId, int dmeSrc, int dmeDst, string data)
        {
            var formatted = "{\"type\": \"" + msgType + "\", \"dme_world_id\": " + dmeWorldId + ", \"src\": " + dmeSrc + ", \"dst\": " + dmeDst + ", \"data\": \"" + data + "\"}";

            Outgoing.Enqueue((DateTime.UtcNow, formatted));
            Interlocked.Add(ref queuedBytes, EstimateEntryBytes(formatted));

            // Backstop: if the queue ever gets too big (e.g. the send loop is stalled),
            // drop the oldest packets rather than growing memory without limit.
            while (Interlocked.Read(ref queuedBytes) > MaxQueueBytes && Outgoing.TryDequeue(out var dropped))
            {
                Interlocked.Add(ref queuedBytes, -EstimateEntryBytes(dropped.Json));
                Interlocked.Increment(ref droppedPackets);
            }

            return;
        }


        private void Log(string msg) {
            //plugin.Log(InternalLogLevel.INFO, msg);
        }


        // Rough memory used by one queued packet: the string (~24 bytes header + 2 bytes per char)
        // plus the queue slot holding the (DateTime, string ref) tuple.
        private static long EstimateEntryBytes(string json) => 24 + 2L * json.Length + 16;

        private static long queuedBytes = 0;
        private static long droppedPackets = 0;

        // Hard limit on queued packet memory. Normal 3-minute traffic should stay well under this.
        public const long MaxQueueBytes = 256L * 1024 * 1024;

        // How often a stats message is sent to websocket clients.
        public static readonly TimeSpan StatsInterval = TimeSpan.FromSeconds(5);

        private string BuildStatsMessage()
        {
            double oldestAgeSeconds = 0;
            if (Outgoing.TryPeek(out var head))
                oldestAgeSeconds = (DateTime.UtcNow - head.CapturedAt).TotalSeconds;

            long workingSet;
            using (var proc = System.Diagnostics.Process.GetCurrentProcess())
                workingSet = proc.WorkingSet64;

            return "[{\"type\": \"stats\""
                + ", \"queue_count\": " + Outgoing.Count
                + ", \"queue_bytes_estimate\": " + Interlocked.Read(ref queuedBytes)
                + ", \"queue_bytes_max\": " + MaxQueueBytes
                + ", \"dropped_packets\": " + Interlocked.Read(ref droppedPackets)
                + ", \"oldest_age_seconds\": " + oldestAgeSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                + ", \"delay_seconds\": " + (int)RelayDelay.TotalSeconds
                + ", \"clients\": " + websocketConnections.Count
                + ", \"gc_heap_bytes\": " + GC.GetTotalMemory(false)
                + ", \"process_working_set_bytes\": " + workingSet
                + "}]";
        }

        private async Task SendToClients(string formatted)
        {
            List<WebSocketClient> ToRemove = new List<WebSocketClient>();

            foreach (var client in websocketConnections.Keys)
            {
                if (!client.IsConnected())
                {
                    ToRemove.Add(client);
                    Log($"PLUGIN:DME: Disconnected websocket! Total websocket clients: {websocketConnections.Count-ToRemove.Count}");
                }
                else
                {
                    try
                    {
                        await client.send(formatted);
                    }
                    catch (Exception ex)
                    {
                        ToRemove.Add(client);
                        plugin.Log(InternalLogLevel.INFO, $"PLUGIN:DME: Error sending data! Removing client! Total websocket clients: {websocketConnections.Count-ToRemove.Count}");
                    }
                }
            }

            foreach (var remove in ToRemove)
            {
                websocketConnections.TryRemove(remove, out _);
                remove.Dispose();
            }
        }

        public async Task DequeueTask()
        {
            DateTime nextStatsAt = DateTime.UtcNow + StatsInterval;
            try {
                while (true)
                {
                    try {
                        // Only release packets captured at least RelayDelay ago.
                        // Packets are enqueued in time order, so stop at the first one that's too new.
                        DateTime now = DateTime.UtcNow;
                        DateTime cutoff = now - RelayDelay;
                        List<string> stringsList = new List<string>();

                        while (stringsList.Count < 10
                               && Outgoing.TryPeek(out var head)
                               && head.CapturedAt <= cutoff
                               && Outgoing.TryDequeue(out var item))
                        {
                            stringsList.Add(item.Json);
                            Interlocked.Add(ref queuedBytes, -EstimateEntryBytes(item.Json));
                        }

                        if (stringsList.Count != 0)
                            await SendToClients("[" + String.Join(",", stringsList) + "]");

                        // Stats are sent immediately, not delayed.
                        if (now >= nextStatsAt)
                        {
                            nextStatsAt = now + StatsInterval;
                            if (!websocketConnections.IsEmpty)
                                await SendToClients(BuildStatsMessage());
                        }
                    }
                    catch (Exception ex)
                    {
                        plugin.Log(InternalLogLevel.INFO, $"PLUGIN:DME: Error sending data! Removing client! Total websocket clients: {websocketConnections.Count} | Error: {ex.ToString()}");
                    }
                    await Task.Delay(1);
                }
            }
            catch (Exception ex)
            {
                plugin.Log(InternalLogLevel.INFO, $"PLUGIN:DME: Error AWAITING!: {websocketConnections.Count} | Error: {ex.ToString()}");
            }
        }

        public async Task AcceptWebSocketClients()
        {
            CancellationToken c = new CancellationToken();
            while (true)
            {
                try {
                    WebSocket socket = await Server.AcceptWebSocketAsync(c);
                    if (socket != null)
                    {
                        WebSocketClient socketClient = new WebSocketClient(socket, plugin);
                        websocketConnections.TryAdd(socketClient, 0);
                        plugin.Log(InternalLogLevel.INFO, $"PLUGIN:DME: New client added to websockets! Total websocket clients: {websocketConnections.Count} | Total Queue: {Outgoing.Count} | Dequeue task status: {dequeueTask.Status}");
                    }      
                }
                catch (Exception ex)
                {
                    plugin.Log(InternalLogLevel.INFO, $"PLUGIN:DME: Error adding new client: Total websocket clients: {websocketConnections.Count} | Total Queue: {Outgoing.Count} | Error: {ex.ToString()}");
                }
                await Task.Delay(1);
            }
        }

    }
}
