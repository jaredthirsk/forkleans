using System;
using System.Buffers;
using System.Threading;
using Microsoft.Extensions.Logging;
using Orleans.Serialization;
using Orleans.Serialization.Serializers;
using Orleans.Serialization.Session;
using Orleans.Serialization.TypeSystem;

namespace Granville.Rpc
{
    /// <summary>
    /// Factory for creating isolated serialization sessions for RPC operations.
    /// RPC client and server are independent Orleans runtimes, so Orleans' reference-tracking
    /// sessions must never span messages: every payload is serialized and deserialized with a
    /// fresh session, forcing value-oriented serialization that is valid across runtimes.
    /// </summary>
    public class RpcSerializationSessionFactory
    {
        private static readonly AsyncLocal<int> ScopeDepth = new();
        private readonly TypeCodec _typeCodec;
        private readonly WellKnownTypeCollection _wellKnownTypes;
        private readonly CodecProvider _codecProvider;
        private readonly ILogger<RpcSerializationSessionFactory> _logger;

        public RpcSerializationSessionFactory(
            TypeCodec typeCodec,
            WellKnownTypeCollection wellKnownTypes,
            CodecProvider codecProvider,
            ILogger<RpcSerializationSessionFactory> logger)
        {
            _typeCodec = typeCodec ?? throw new ArgumentNullException(nameof(typeCodec));
            _wellKnownTypes = wellKnownTypes ?? throw new ArgumentNullException(nameof(wellKnownTypes));
            _codecProvider = codecProvider ?? throw new ArgumentNullException(nameof(codecProvider));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>
        /// Creates a fresh serialization session with no pre-existing references.
        /// Dispose it after a single serialize or deserialize operation.
        /// </summary>
        public SerializerSession CreateSession()
        {
            return new SerializerSession(_typeCodec, _wellKnownTypes, _codecProvider);
        }

        /// <summary>
        /// Serializes a value as a single payload using one isolated session.
        /// </summary>
        public byte[] SerializeWithIsolatedSession<T>(Serializer serializer, T value)
        {
            using var rpcScope = EnterRpcScope();
            using var session = CreateSession();
            var writer = new ArrayBufferWriter<byte>();
            serializer.Serialize(value, writer, session);
            return writer.WrittenMemory.ToArray();
        }

        /// <summary>
        /// Deserializes a payload using one isolated session.
        /// </summary>
        public T DeserializeWithIsolatedSession<T>(Serializer serializer, ReadOnlyMemory<byte> data)
        {
            if (data.Length == 0)
            {
                return default!;
            }

            using var rpcScope = EnterRpcScope();
            using var session = CreateSession();
            return serializer.Deserialize<T>(data, session);
        }

        /// <summary>
        /// Whether serialization is currently processing an isolated RPC payload. Observer
        /// codecs use this to select the keyed RPC grain factory without changing normal
        /// Orleans reference binding in co-hosted processes.
        /// </summary>
        internal static bool IsRpcScopeActive => ScopeDepth.Value > 0;

        private static IDisposable EnterRpcScope()
        {
            ScopeDepth.Value++;
            return new SerializationScope();
        }

        private sealed class SerializationScope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                ScopeDepth.Value--;
            }
        }
    }
}
