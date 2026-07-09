using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using LiteNetLib;
using Xunit;
using Granville.Rpc.Transport.LiteNetLib;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Regression coverage for WP-C-1 Finding 2: <see cref="LiteNetLibTransport.OnPeerDisconnected"/>
    /// used to remove peer-table entries by key alone (<c>TryRemove(key)</c>). Because
    /// <c>NetPeer.Id</c> is pooled/reused by LiteNetLib and a client reconnecting from the same
    /// source port yields the same <see cref="IPEndPoint"/>, a disconnect event for a now-stale
    /// peer that is processed *after* a newer connect event already overwrote the same key would
    /// evict the newer, live peer's mapping - not the stale one.
    ///
    /// Reproducing the actual event ordering through real LiteNetLib sockets is exactly what the
    /// original review could not do (the finding is disclosed as "latent... unproven by testing");
    /// LiteNetLib's own event sequencing generally emits disconnect-before-reconnect, so the
    /// dangerous ordering isn't reachable through the public transport API in practice. Instead,
    /// this test drives the exact removal primitive the transport now uses
    /// (<see cref="LiteNetLibTransport.TryRemoveIfCurrent{TKey}"/>, made visible to this assembly via
    /// <c>InternalsVisibleTo</c>) directly against the dictionary, constructing the race explicitly:
    /// old peer connects, new peer overwrites the same key (simulating an Id/endpoint reused by a
    /// reconnect), then the stale disconnect for the old peer arrives. This proves both that the
    /// pre-fix primitive (plain <c>TryRemove(key)</c>) is wrong, and that the fixed primitive
    /// (value-checked removal) is correct - independent of whether real LiteNetLib scheduling can
    /// ever surface the ordering.
    /// </summary>
    public class LiteNetLibPeerDictionaryEvictionTests
    {
        [Fact]
        public void TryRemoveIfCurrent_Does_Not_Evict_A_Newer_Peer_That_Reused_The_Same_Key()
        {
            var dictionary = new ConcurrentDictionary<int, NetPeer>();
            var oldPeer = CreateDetachedPeer(id: 1);
            var newPeer = CreateDetachedPeer(id: 1); // Same Id, reused by a pooled reconnect.

            dictionary[1] = oldPeer;
            // The new connect event overwrites the mapping before the old peer's disconnect event
            // is processed - exactly the reordering the finding describes.
            dictionary[1] = newPeer;

            var removed = LiteNetLibTransport.TryRemoveIfCurrent(dictionary, 1, oldPeer);

            Assert.False(removed, "TryRemoveIfCurrent reported removing a mapping it should have left alone.");
            Assert.True(dictionary.TryGetValue(1, out var current), "The live (new) peer's mapping was evicted by a stale disconnect.");
            Assert.Same(newPeer, current);
        }

        [Fact]
        public void TryRemoveIfCurrent_Removes_The_Mapping_When_It_Is_Still_Current()
        {
            var dictionary = new ConcurrentDictionary<int, NetPeer>();
            var peer = CreateDetachedPeer(id: 1);
            dictionary[1] = peer;

            var removed = LiteNetLibTransport.TryRemoveIfCurrent(dictionary, 1, peer);

            Assert.True(removed);
            Assert.False(dictionary.ContainsKey(1));
        }

        [Fact]
        public void Unconditional_TryRemove_By_Key_Would_Have_Evicted_The_Newer_Peer()
        {
            // Documents exactly what the pre-fix code did wrong: TryRemove(key) has no way to
            // distinguish "the stale peer I'm disconnecting" from "whatever peer is there now".
            var dictionary = new ConcurrentDictionary<int, NetPeer>();
            var oldPeer = CreateDetachedPeer(id: 1);
            var newPeer = CreateDetachedPeer(id: 1);

            dictionary[1] = oldPeer;
            dictionary[1] = newPeer;

            var removedSomething = dictionary.TryRemove(1, out var removedValue);

            Assert.True(removedSomething);
            Assert.Same(newPeer, removedValue); // The live peer, wrongly evicted.
            Assert.False(dictionary.ContainsKey(1));
        }

        /// <summary>
        /// Constructs a real, functional <see cref="NetPeer"/> without any actual socket/network
        /// activity, via LiteNetLib's internal <c>NetPeer(NetManager, IPEndPoint, int)</c>
        /// constructor, so these tests exercise the real peer type rather than a synthetic stand-in.
        /// </summary>
        private static NetPeer CreateDetachedPeer(int id)
        {
            var manager = new NetManager(new NoOpListener());
            var ctor = typeof(NetPeer).GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                types: new[] { typeof(NetManager), typeof(IPEndPoint), typeof(int) },
                modifiers: null);
            return (NetPeer)ctor.Invoke(new object[] { manager, new IPEndPoint(IPAddress.Loopback, 44444), id });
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
