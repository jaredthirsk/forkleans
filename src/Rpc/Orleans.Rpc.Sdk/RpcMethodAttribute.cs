using System;

namespace Granville.Rpc
{
    /// <summary>
    /// Marks a grain interface method as an RPC method with specific delivery guarantees.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public class RpcMethodAttribute : Attribute
    {
        /// <summary>
        /// Gets or sets the delivery mode for this RPC method. Defaults to
        /// <see cref="RpcDeliveryMode.ReliableOrdered"/> so that attributing a method for an
        /// unrelated property (e.g. <see cref="MaxMessageSize"/>) without an explicit
        /// <see cref="DeliveryMode"/> choice agrees with <see cref="RpcDeliveryModeResolver"/>'s
        /// no-attribute default rather than silently downgrading ordering guarantees.
        /// </summary>
        public RpcDeliveryMode DeliveryMode { get; set; } = RpcDeliveryMode.ReliableOrdered;

        /// <summary>
        /// Gets or sets whether this method supports IAsyncEnumerable responses.
        /// </summary>
        public bool SupportsAsyncEnumerable { get; set; }

        /// <summary>
        /// Gets or sets the maximum message size in bytes.
        /// </summary>
        public int MaxMessageSize { get; set; } = 65536; // 64KB default

        /// <summary>
        /// Gets or sets whether to compress the message payload.
        /// </summary>
        public bool EnableCompression { get; set; }
    }

    /// <summary>
    /// Specifies the delivery mode for RPC messages.
    /// </summary>
    public enum RpcDeliveryMode
    {
        /// <summary>
        /// Best-effort delivery. Messages may be lost.
        /// </summary>
        Unreliable,

        /// <summary>
        /// Reliable delivery with retries. Messages are guaranteed to be delivered.
        /// </summary>
        Reliable,

        /// <summary>
        /// Reliable and ordered delivery. Messages are delivered in order.
        /// </summary>
        ReliableOrdered
    }
}