using System;
using System.Collections.Generic;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;

namespace Granville.Rpc.Protocol
{
    /// <summary>
    /// RPC wire protocol version constants.
    /// </summary>
    public static class RpcProtocolVersion
    {
        /// <summary>
        /// The current protocol version. Version 5 adds response-free one-way grain requests.
        /// </summary>
        public const int Current = 5;
    }

    /// <summary>
    /// Base class for all RPC messages.
    /// </summary>
    [GenerateSerializer]
    public abstract class RpcMessage
    {
        /// <summary>
        /// Unique message ID for correlation.
        /// </summary>
        [Id(0)]
        public Guid MessageId { get; set; } = Guid.NewGuid();

        /// <summary>
        /// Timestamp when the message was created.
        /// </summary>
        [Id(1)]
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Request message for RPC calls.
    /// </summary>
    [GenerateSerializer]
    public class RpcRequest : RpcMessage
    {
        /// <summary>
        /// Target grain ID.
        /// </summary>
        [Id(2)]
        public GrainId GrainId { get; set; } = default!;

        /// <summary>
        /// Interface type, used for connection routing and diagnostics.
        /// </summary>
        [Id(3)]
        public GrainInterfaceType InterfaceType { get; set; } = default!;

        /// <summary>
        /// The Orleans generated invokable for the target method, serialized as a single
        /// polymorphic object with an isolated session. Carries the method identity
        /// (including overload resolution) and the typed arguments.
        /// </summary>
        [Id(4)]
        public byte[] InvokablePayload { get; set; } = Array.Empty<byte>();

        /// <summary>
        /// Request timeout in milliseconds.
        /// </summary>
        [Id(5)]
        public int TimeoutMs { get; set; } = 30000;

        /// <summary>
        /// Optional target zone ID for zone-aware routing.
        /// </summary>
        [Id(6)]
        public int? TargetZoneId { get; set; }

        /// <summary>
        /// Whether the caller has declared this request one-way. The server executes the
        /// invocation but does not allocate, serialize, or send a response.
        /// </summary>
        [Id(7)]
        public bool IsOneWay { get; set; }
    }

    /// <summary>
    /// Response message for RPC calls.
    /// </summary>
    [GenerateSerializer]
    public class RpcResponse : RpcMessage
    {
        /// <summary>
        /// ID of the request this is responding to.
        /// </summary>
        [Id(2)]
        public Guid RequestId { get; set; }

        /// <summary>
        /// Whether the call succeeded.
        /// </summary>
        [Id(3)]
        public bool Success { get; set; }

        /// <summary>
        /// Serialized result (if success) or exception (if failure).
        /// </summary>
        [Id(4)]
        public byte[] Payload { get; set; } = Array.Empty<byte>();

        /// <summary>
        /// Error message if the call failed.
        /// </summary>
        [Id(5)]
        public string ErrorMessage { get; set; } = string.Empty;
    }

    /// <summary>
    /// Heartbeat message to keep connections alive.
    /// </summary>
    [GenerateSerializer]
    public class RpcHeartbeat : RpcMessage
    {
        /// <summary>
        /// Client or server ID.
        /// </summary>
        [Id(2)]
        public string SourceId { get; set; } = string.Empty;
    }

    /// <summary>
    /// Connection handshake message.
    /// </summary>
    [GenerateSerializer]
    public class RpcHandshake : RpcMessage
    {
        /// <summary>
        /// Client ID.
        /// </summary>
        [Id(2)] // TODO FIXME: Fork cleanup - The Id should start at 0, even though there is a base class with serialized properties.
        public string ClientId { get; set; } = string.Empty;

        /// <summary>
        /// Protocol version.
        /// </summary>
        [Id(3)]
        public int ProtocolVersion { get; set; } = RpcProtocolVersion.Current;

        /// <summary>
        /// Supported features.
        /// </summary>
        [Id(4)]
        public string[] Features { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Snapshot of live client observer ids. The server binds these registrations to this
        /// connection before acknowledging the handshake, including on reconnect.
        /// </summary>
        [Id(5)]
        public GrainId[] ObserverIds { get; set; } = Array.Empty<GrainId>();
    }

    /// <summary>
    /// Adds or removes observer registrations on an already-handshaken connection.
    /// </summary>
    [GenerateSerializer]
    public sealed class RpcObserverRegistration : RpcMessage
    {
        /// <summary>
        /// Observer ids affected by this control message.
        /// </summary>
        [Id(2)]
        public GrainId[] ObserverIds { get; set; } = Array.Empty<GrainId>();

        /// <summary>
        /// Whether the ids are being removed instead of added.
        /// </summary>
        [Id(3)]
        public bool Remove { get; set; }
    }

    /// <summary>
    /// A server-to-client observer invocation.
    /// </summary>
    [GenerateSerializer]
    public sealed class RpcObserverRequest : RpcMessage
    {
        /// <summary>
        /// Exact client object id to invoke.
        /// </summary>
        [Id(2)]
        public GrainId ObserverId { get; set; }

        /// <summary>
        /// Registered observer interface expected by the sender.
        /// </summary>
        [Id(3)]
        public GrainInterfaceType InterfaceType { get; set; }

        /// <summary>
        /// Serialized Orleans generated observer invokable.
        /// </summary>
        [Id(4)]
        public byte[] InvokablePayload { get; set; } = Array.Empty<byte>();

        /// <summary>
        /// Whether the client must return a correlated <see cref="RpcResponse"/> whose
        /// <see cref="RpcResponse.RequestId"/> equals this message's <see cref="RpcMessage.MessageId"/>.
        /// </summary>
        [Id(5)]
        public bool ResponseExpected { get; set; }
    }

    /// <summary>
    /// A client diagnostic rejecting an invalid or overloaded observer invocation.
    /// </summary>
    public enum RpcObserverRejectionKind
    {
        /// <summary>The observer id has no live local target and its route is stale.</summary>
        UnknownTarget = 0,

        /// <summary>The callback named an interface other than the registered interface.</summary>
        InterfaceMismatch = 1,

        /// <summary>The callback payload was not an allowed generated observer invokable.</summary>
        InvalidInvokable = 2,

        /// <summary>The bounded callback queue was temporarily full.</summary>
        Overloaded = 3,

        /// <summary>The local observer entry has been permanently stopped.</summary>
        ClientStopped = 4,

        /// <summary>The physical connection which delivered the callback was not validated.</summary>
        ConnectionNotValidated = 5
    }

    /// <summary>
    /// A client diagnostic rejecting an invalid or overloaded observer invocation.
    /// </summary>
    [GenerateSerializer]
    public sealed class RpcObserverRejection : RpcMessage
    {
        /// <summary>
        /// Observer id which was rejected.
        /// </summary>
        [Id(2)]
        public GrainId ObserverId { get; set; }

        /// <summary>
        /// Human-readable rejection reason for diagnostics.
        /// </summary>
        [Id(3)]
        public string Reason { get; set; } = string.Empty;

        /// <summary>
        /// Machine-readable disposition. Only definitive stale-target kinds permit the server
        /// to remove the observer route; overload and validation failures are non-destructive.
        /// </summary>
        [Id(4)]
        public RpcObserverRejectionKind Kind { get; set; }
    }

    /// <summary>
    /// Handshake acknowledgment from server.
    /// </summary>
    [GenerateSerializer]
    public class RpcHandshakeAck : RpcMessage
    {
        /// <summary>
        /// Server ID.
        /// </summary>
        [Id(2)]
        public string ServerId { get; set; } = string.Empty;

        /// <summary>
        /// Protocol version accepted.
        /// </summary>
        [Id(3)]
        public int ProtocolVersion { get; set; } = RpcProtocolVersion.Current;

        /// <summary>
        /// Grain manifest from the server.
        /// </summary>
        [Id(4)]
        public RpcGrainManifest GrainManifest { get; set; } = new();

        /// <summary>
        /// Zone ID that this server handles (for zone-aware servers).
        /// </summary>
        [Id(5)]
        public int? ZoneId { get; set; }

        /// <summary>
        /// Mapping of zone IDs to server IDs for zone routing.
        /// </summary>
        [Id(6)]
        public Dictionary<int, string> ZoneToServerMapping { get; set; } = new();
    }

    /// <summary>
    /// Simplified grain manifest for RPC.
    /// </summary>
    [GenerateSerializer]
    public class RpcGrainManifest
    {
        /// <summary>
        /// Mapping of interface type to grain type.
        /// </summary>
        [Id(0)]
        public Dictionary<string, string> InterfaceToGrainMappings { get; set; } = new();

        /// <summary>
        /// Grain type properties.
        /// </summary>
        [Id(1)]
        public Dictionary<string, Dictionary<string, string>> GrainProperties { get; set; } = new();

        /// <summary>
        /// Interface properties.
        /// </summary>
        [Id(2)]
        public Dictionary<string, Dictionary<string, string>> InterfaceProperties { get; set; } = new();

        /// <summary>
        /// Mapping of grain interface type id to a deterministic contract hash of the
        /// interface's method signatures. Used by clients to fail loudly at handshake time
        /// when client and server disagree on an interface's contract.
        /// </summary>
        [Id(3)]
        public Dictionary<string, string> InterfaceContractHashes { get; set; } = new();
    }

}
