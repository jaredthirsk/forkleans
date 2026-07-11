using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orleans.Runtime;
using Xunit;
using Granville.Rpc.Configuration;
using Granville.Rpc.Hosting;
using Granville.Rpc.Transport;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Unit-level coverage for the validation-1 fix pass on the rpc-client-resilience spec:
    /// option validation (M3), backoff NaN-proofing (M3), stale-zone pruning on handshake
    /// refresh (M4), the null-connection guard (L2), and the typed exception from a disposed
    /// placeholder connection (L5). See
    /// openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/validation-1.md.
    /// </summary>
    public class ReconnectionPolicyUnitTests
    {
        private static RpcClientOptionsValidator CreateValidator(Action<RpcClientOptions> configure = null)
        {
            var options = new RpcClientOptions();
            configure?.Invoke(options);
            return new RpcClientOptionsValidator(Options.Create(options));
        }

        [Fact]
        public void Default_Options_Validate()
        {
            CreateValidator().ValidateConfiguration();
        }

        [Theory]
        [InlineData(1.0)]   // documented as "[0, 1)": >= 1 collapses backoff to zero delay
        [InlineData(1.5)]
        [InlineData(-0.1)]
        [InlineData(double.NaN)]
        public void JitterFactor_Outside_Zero_To_One_Is_Rejected(double jitter)
        {
            var validator = CreateValidator(o => o.Reconnection.JitterFactor = jitter);
            Assert.Throws<OrleansConfigurationException>(() => validator.ValidateConfiguration());
        }

        [Theory]
        [InlineData(0.5)]   // shrinking "backoff" degrades toward a zero-delay hot loop
        [InlineData(-2.0)]
        [InlineData(double.NaN)]
        public void BackoffMultiplier_Below_One_Is_Rejected(double multiplier)
        {
            var validator = CreateValidator(o => o.Reconnection.BackoffMultiplier = multiplier);
            Assert.Throws<OrleansConfigurationException>(() => validator.ValidateConfiguration());
        }

        [Theory]
        [InlineData(0)]     // undefined semantics; Enabled=false is the way to disable
        [InlineData(-2)]
        public void MaxAttempts_Zero_Or_Below_MinusOne_Is_Rejected(int maxAttempts)
        {
            var validator = CreateValidator(o => o.Reconnection.MaxAttempts = maxAttempts);
            Assert.Throws<OrleansConfigurationException>(() => validator.ValidateConfiguration());
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(1)]
        [InlineData(10)]
        public void MaxAttempts_MinusOne_Or_Positive_Is_Accepted(int maxAttempts)
        {
            CreateValidator(o => o.Reconnection.MaxAttempts = maxAttempts).ValidateConfiguration();
        }

        [Fact]
        public void Negative_Delays_Are_Rejected()
        {
            Assert.Throws<OrleansConfigurationException>(() =>
                CreateValidator(o => o.Reconnection.InitialDelayMs = -1).ValidateConfiguration());
            Assert.Throws<OrleansConfigurationException>(() =>
                CreateValidator(o => o.Reconnection.MaxDelayMs = -1).ValidateConfiguration());
            Assert.Throws<OrleansConfigurationException>(() =>
                CreateValidator(o => o.RetryDelayMs = -1).ValidateConfiguration());
        }

        [Fact]
        public void NonPositive_Timeouts_Are_Rejected()
        {
            Assert.Throws<OrleansConfigurationException>(() =>
                CreateValidator(o => o.ConnectionTimeoutMs = 0).ValidateConfiguration());
            Assert.Throws<OrleansConfigurationException>(() =>
                CreateValidator(o => o.RequestTimeoutMs = 0).ValidateConfiguration());
        }

        /// <summary>
        /// Validation-1 M3's crash case: InitialDelayMs = 0 with unlimited attempts drives
        /// Math.Pow to +infinity around attempt 1024, 0 x infinity = NaN, and
        /// TimeSpan.FromMilliseconds(NaN) used to throw inside the reconnect loop - stranding
        /// the connection in Reconnecting with no Failed transition and no cleanup.
        /// </summary>
        [Fact]
        public void ComputeReconnectDelay_Survives_Backoff_Overflow_With_Zero_InitialDelay()
        {
            var options = new RpcReconnectionOptions
            {
                InitialDelayMs = 0,
                BackoffMultiplier = 2.0,
                MaxDelayMs = 30_000,
                JitterFactor = 0.2,
                MaxAttempts = -1,
            };

            foreach (var attempt in new[] { 1, 2, 1024, 1500, int.MaxValue })
            {
                var delay = OutsideRpcClient.ComputeReconnectDelay(attempt, options);
                Assert.InRange(delay.TotalMilliseconds, 0, options.MaxDelayMs * (1.0 + options.JitterFactor));
            }
        }

        [Fact]
        public void ComputeReconnectDelay_Follows_Backoff_Formula_Within_Jitter()
        {
            var options = new RpcReconnectionOptions
            {
                InitialDelayMs = 500,
                BackoffMultiplier = 2.0,
                MaxDelayMs = 30_000,
                JitterFactor = 0.2,
            };

            // attempt 3: 500 * 2^2 = 2000ms, jittered by [0.8, 1.2].
            var delay = OutsideRpcClient.ComputeReconnectDelay(3, options);
            Assert.InRange(delay.TotalMilliseconds, 2000 * 0.8, 2000 * 1.2);

            // attempt 10: 500 * 2^9 = 256000ms, capped at 30000 before jitter.
            delay = OutsideRpcClient.ComputeReconnectDelay(10, options);
            Assert.InRange(delay.TotalMilliseconds, 30_000 * 0.8, 30_000 * 1.2);
        }

        // ---- Zone mapping refresh (validation-1 M4) ----

        private static RpcConnectionManager CreateManager() =>
            new RpcConnectionManager(NullLogger<RpcConnectionManager>.Instance);

        private static RpcConnection CreateConnection(string serverId, int port) =>
            new RpcConnection(serverId, new IPEndPoint(IPAddress.Loopback, port),
                new FakeTransport(), NullLogger<RpcConnectionManager>.Instance);

        [Fact]
        public async Task Refresh_Prunes_Zones_The_Server_No_Longer_Claims()
        {
            using var manager = CreateManager();
            await manager.AddConnectionAsync("s1", CreateConnection("s1", 1111));
            manager.UpdateZoneMappings(new Dictionary<int, string> { [1] = "s1" });

            Assert.Equal("s1", manager.GetZoneMappings()[1]);

            // The server restarts owning zone 2: zone 1 must not keep routing to it.
            manager.RefreshServerZoneMappings("s1", claimedZoneId: 2, zoneToServerMapping: null);

            var mappings = manager.GetZoneMappings();
            Assert.False(mappings.ContainsKey(1), "stale zone 1 mapping should have been pruned");
            Assert.Equal("s1", mappings[2]);
        }

        [Fact]
        public async Task Refresh_Retains_Zones_The_Server_Still_Claims()
        {
            using var manager = CreateManager();
            await manager.AddConnectionAsync("s1", CreateConnection("s1", 1111));
            manager.UpdateZoneMappings(new Dictionary<int, string> { [1] = "s1" });

            manager.RefreshServerZoneMappings("s1", claimedZoneId: 1,
                zoneToServerMapping: new Dictionary<int, string> { [1] = "s1", [7] = "s1" });

            var mappings = manager.GetZoneMappings();
            Assert.Equal("s1", mappings[1]);
            Assert.Equal("s1", mappings[7]);
        }

        [Fact]
        public async Task Refresh_Does_Not_Touch_Other_Servers_Mappings()
        {
            using var manager = CreateManager();
            await manager.AddConnectionAsync("s1", CreateConnection("s1", 1111));
            await manager.AddConnectionAsync("s2", CreateConnection("s2", 2222));
            manager.UpdateZoneMappings(new Dictionary<int, string> { [1] = "s1", [2] = "s2" });

            // s1's refresh claims zone 3 and reports s2 still owning zone 2; s2's mapping must
            // survive untouched and s1's stale zone 1 must go.
            manager.RefreshServerZoneMappings("s1", claimedZoneId: 3,
                zoneToServerMapping: new Dictionary<int, string> { [2] = "s2", [3] = "s1" });

            var mappings = manager.GetZoneMappings();
            Assert.False(mappings.ContainsKey(1));
            Assert.Equal("s2", mappings[2]);
            Assert.Equal("s1", mappings[3]);
        }

        [Fact]
        public async Task Refresh_Ignores_Claims_An_Ack_Makes_About_Other_Servers()
        {
            using var manager = CreateManager();
            await manager.AddConnectionAsync("s1", CreateConnection("s1", 1111));
            await manager.AddConnectionAsync("s2", CreateConnection("s2", 2222));
            manager.UpdateZoneMappings(new Dictionary<int, string> { [2] = "s2" });

            // s1's ack asserts zone 2 belongs to s3 and zone 9 to s2. A server is authoritative
            // only for itself (validation-2 V2-5): neither cross-server claim may be applied —
            // an applied re-point would never be reconciled by any later refresh.
            manager.RefreshServerZoneMappings("s1", claimedZoneId: 1,
                zoneToServerMapping: new Dictionary<int, string> { [1] = "s1", [2] = "s3", [9] = "s2" });

            var mappings = manager.GetZoneMappings();
            Assert.Equal("s1", mappings[1]);
            Assert.Equal("s2", mappings[2]);
            Assert.False(mappings.ContainsKey(9));
        }

        [Fact]
        public async Task Refresh_With_No_Claimed_Zones_Prunes_All_Of_That_Servers_Zones()
        {
            using var manager = CreateManager();
            await manager.AddConnectionAsync("s1", CreateConnection("s1", 1111));
            manager.UpdateZoneMappings(new Dictionary<int, string> { [1] = "s1", [5] = "s1", [6] = "s2" });

            // A restart into a zone-less configuration: the ack carries no zone information.
            manager.RefreshServerZoneMappings("s1", claimedZoneId: null, zoneToServerMapping: null);

            var mappings = manager.GetZoneMappings();
            Assert.False(mappings.ContainsKey(1));
            Assert.False(mappings.ContainsKey(5));
            Assert.Equal("s2", mappings[6]);
        }

        // ---- Null connection guard (validation-1 L2) ----

        [Fact]
        public async Task AddConnectionAsync_Rejects_Null_Connection()
        {
            using var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(
                () => manager.AddConnectionAsync("s1", null));
        }

        // ---- Disposed placeholder connection (validation-1 L5) ----

        [Fact]
        public async Task Disposed_Connection_Throws_Typed_ConnectionLost_Not_ObjectDisposed()
        {
            var connection = CreateConnection("s1", 1111);
            connection.Dispose();

            var ex = await Assert.ThrowsAsync<RpcConnectionLostException>(
                () => connection.SendAsync(new byte[] { 1 }, RpcDeliveryMode.ReliableOrdered, CancellationToken.None));
            Assert.Equal("s1", ex.ServerId);
        }

        private sealed class FakeTransport : IRpcTransport
        {
            public event EventHandler<RpcDataReceivedEventArgs> DataReceived { add { } remove { } }
            public event EventHandler<RpcConnectionEventArgs> ConnectionEstablished { add { } remove { } }
            public event EventHandler<RpcConnectionEventArgs> ConnectionClosed { add { } remove { } }

            public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task SendAsync(IPEndPoint remoteEndpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken) => Task.CompletedTask;
            public void Dispose() { }
        }
    }
}
