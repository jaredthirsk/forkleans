using System;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Granville.Rpc.Configuration;
using Granville.Rpc.Transport.LiteNetLib;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Regression coverage for WP-C-1 Finding 1: <see cref="LiteNetLibClientTransport.SendAsync"/>
    /// reads the volatile <c>_serverPeer</c> field more than once in its check-then-act guard
    /// (<c>_serverPeer == null || _serverPeer.ConnectionState != Connected</c>, then again in
    /// <c>_serverPeer.Send(...)</c>). Because <c>OnPeerDisconnected</c> can null the field out
    /// concurrently from LiteNetLib's own thread (<c>UnsyncedEvents = true</c>), a disconnect
    /// landing between two of those reads turns the intended
    /// <see cref="InvalidOperationException"/>("Not connected to server.") into an unhandled
    /// <see cref="NullReferenceException"/>.
    ///
    /// This test does not rely on a real network connection - LiteNetLib's own connect/disconnect
    /// event timing is far too coarse (and non-deterministic) to reliably land in a
    /// nanosecond-wide window. Instead it drives the transport's public <see cref="INetEventListener"/>
    /// callbacks (<c>OnPeerConnected</c>/<c>OnPeerDisconnected</c>) directly from a tight background
    /// loop, racing them against a tight foreground loop of <c>SendAsync</c> calls, using a real
    /// (but network-less) <see cref="NetPeer"/> instance constructed via its internal constructor.
    /// Because both loops run as fast as possible for a large number of iterations, ordinary OS
    /// thread-scheduling jitter is enough to occasionally interleave a disconnect between the two
    /// reads, reproducing the exact race the finding describes.
    /// </summary>
    public class LiteNetLibClientTransportRaceTests
    {
        [Fact]
        public async Task SendAsync_Never_Throws_NullReferenceException_When_Disconnect_Races_Send()
        {
            var transport = new LiteNetLibClientTransport(
                NullLogger<LiteNetLibClientTransport>.Instance,
                Options.Create(new RpcTransportOptions()),
                Options.Create(new LiteNetLibOptions()));

            var peer = CreateDetachedPeer();
            var endpoint = new IPEndPoint(IPAddress.Loopback, 22222);

            // Kept short and stopped the instant the bug is observed (see cts.Cancel() below): this
            // test spins two CPU-bound threads, and the suite has previously shown that heavy,
            // sustained CPU contention from one test class can starve unrelated timing-sensitive
            // tests (RetryCorrelationTests) when xUnit runs classes in parallel - see WP-C-1's
            // "Test-suite interaction" note. Empirically, the pre-fix race reproduced within
            // 20-30ms in every one of several repeated runs, so 800ms leaves a wide (25x+) safety
            // margin for slower CI hardware while keeping the passing (fixed) case's fixed CPU-bound
            // cost small.
            const int DurationMs = 800;
            using var cts = new CancellationTokenSource(DurationMs);

            Exception observedBug = null;
            var connectDisconnectCycles = 0L;
            var sendAttempts = 0L;

            var flipperTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    transport.OnPeerConnected(peer);
                    transport.OnPeerDisconnected(peer, default);
                    connectDisconnectCycles++;
                }
            });

            var senderTask = Task.Run(async () =>
            {
                var payload = new byte[] { 1, 2, 3, 4 };
                while (!cts.IsCancellationRequested)
                {
                    sendAttempts++;
                    try
                    {
                        await transport.SendAsync(endpoint, payload, RpcDeliveryMode.Unreliable, CancellationToken.None);
                    }
                    catch (InvalidOperationException)
                    {
                        // Expected: "Not connected to server." - the correct outcome when a
                        // disconnect is observed cleanly (no torn read).
                    }
                    catch (NullReferenceException nre)
                    {
                        // This is exactly the bug: a disconnect landed between two reads of
                        // _serverPeer inside the same check-then-act expression/call. Stop both
                        // loops immediately instead of burning the rest of the CPU-bound duration.
                        observedBug ??= nre;
                        cts.Cancel();
                    }
                }
            });

            await Task.WhenAll(flipperTask, senderTask);

            Assert.True(connectDisconnectCycles > 1000, $"Only {connectDisconnectCycles} connect/disconnect cycles ran - widen the race window.");
            Assert.True(sendAttempts > 1000, $"Only {sendAttempts} send attempts ran - widen the race window.");

            Assert.True(observedBug is null,
                "SendAsync threw NullReferenceException instead of InvalidOperationException - " +
                "a disconnect raced a torn read of _serverPeer. " + observedBug);
        }

        /// <summary>
        /// Constructs a real, functional <see cref="NetPeer"/> without any actual socket/network
        /// activity, via LiteNetLib's internal <c>NetPeer(NetManager, IPEndPoint, int)</c>
        /// constructor. Its <see cref="NetPeer.ConnectionState"/> reads as <c>Connected</c> by
        /// default, which is exactly what's needed to exercise <see cref="LiteNetLibClientTransport.SendAsync"/>'s
        /// guard clause.
        /// </summary>
        private static NetPeer CreateDetachedPeer()
        {
            var manager = new NetManager(new NoOpListener());
            var ctor = typeof(NetPeer).GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                types: new[] { typeof(NetManager), typeof(IPEndPoint), typeof(int) },
                modifiers: null);
            return (NetPeer)ctor.Invoke(new object[] { manager, new IPEndPoint(IPAddress.Loopback, 33333), 1 });
        }

        private sealed class NoOpListener : INetEventListener
        {
            public void OnPeerConnected(NetPeer peer) { }
            public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo) { }
            public void OnNetworkError(IPEndPoint endPoint, System.Net.Sockets.SocketError socketError) { }
            public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod) { }
            public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) { }
            public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }
            public void OnConnectionRequest(ConnectionRequest request) { }
        }
    }
}
