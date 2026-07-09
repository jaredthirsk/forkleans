using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Granville.Rpc.Configuration;
using Granville.Rpc.Hosting;

namespace Granville.Rpc.Transport.Ruffles
{
    /// <summary>
    /// Extension methods for configuring Ruffles transport.
    /// </summary>
    public static class RufflesExtensions
    {
        // WP-C-1 Finding 3: with the D8 MTU workaround, the RPC handshake (sent ReliableOrdered)
        // hits a Ruffles 11.1.9 library defect in ReliableOrderedChannel's resend path
        // (ArgumentException: Offset and length were out of bounds) for any handshake payload of
        // realistic size - i.e. every real RPC connection attempt over Ruffles hangs until it times
        // out. Rather than let a consumer discover that via a silent hung handshake, fail loudly and
        // immediately at registration time. Remove this guard once the upstream Ruffles defect is
        // fixed (see RufflesTransport.StartAsync/ConnectAsync comments and
        // TransportStressTests.Ruffles_Many_Concurrent_Clients_Exchange_Messages_While_Connections_Churn's
        // skip reason).
        internal const string NotUsableMessage =
            "The Ruffles RPC transport cannot currently complete a handshake for real traffic: " +
            "it depends on a Ruffles 11.1.9 library defect fix (ReliableOrderedChannel's resend " +
            "path throws for handshake-sized payloads - see src/Rpc/Orleans.Rpc.Transport.Ruffles/" +
            "RufflesTransport.cs and granville/docs/reviews/WP-C-1.md, Finding 3). Use " +
            "UseLiteNetLib() instead until that is resolved.";

        /// <summary>
        /// Configures the RPC server to use Ruffles transport.
        /// </summary>
        /// <exception cref="NotSupportedException">
        /// Always thrown today - see <see cref="NotUsableMessage"/>.
        /// </exception>
        public static IRpcServerBuilder UseRuffles(this IRpcServerBuilder builder)
        {
            throw new NotSupportedException(NotUsableMessage);
        }

        /// <summary>
        /// Configures the RPC client to use Ruffles transport.
        /// </summary>
        /// <exception cref="NotSupportedException">
        /// Always thrown today - see <see cref="NotUsableMessage"/>.
        /// </exception>
        public static IRpcClientBuilder UseRuffles(this IRpcClientBuilder builder)
        {
            throw new NotSupportedException(NotUsableMessage);
        }

        /// <summary>
        /// The registration logic <see cref="UseRuffles(IRpcServerBuilder)"/> ran before the guard
        /// above was added. Restore this (and the client equivalent) once the underlying Ruffles
        /// defect is fixed - see <see cref="NotUsableMessage"/>.
        /// </summary>
        private static IRpcServerBuilder RegisterServer(IRpcServerBuilder builder)
        {
            builder.Services.Configure<RpcTransportOptions>(options =>
            {
                options.TransportType = "Ruffles";
            });

            // Replace any existing transport factory
            builder.Services.RemoveAll<IRpcTransportFactory>();
            builder.Services.AddSingleton<IRpcTransportFactory>(_ => new RufflesTransportFactory(isServer: true));

            // Register default Ruffles options
            builder.Services.TryAddSingleton<IOptions<RufflesOptions>>(sp =>
                Microsoft.Extensions.Options.Options.Create(new RufflesOptions()));

            return builder;
        }

        /// <summary>
        /// The registration logic <see cref="UseRuffles(IRpcClientBuilder)"/> ran before the guard
        /// above was added. Restore this (and the server equivalent) once the underlying Ruffles
        /// defect is fixed - see <see cref="NotUsableMessage"/>.
        /// </summary>
        private static IRpcClientBuilder RegisterClient(IRpcClientBuilder builder)
        {
            builder.Services.Configure<RpcTransportOptions>(options =>
            {
                options.TransportType = "Ruffles";
            });

            // Replace any existing transport factory
            builder.Services.RemoveAll<IRpcTransportFactory>();
            builder.Services.AddSingleton<IRpcTransportFactory>(_ => new RufflesTransportFactory(isServer: false));

            // Register default Ruffles options
            builder.Services.TryAddSingleton<IOptions<RufflesOptions>>(sp =>
                Microsoft.Extensions.Options.Options.Create(new RufflesOptions()));

            return builder;
        }

        /// <summary>
        /// Configures Ruffles-specific options.
        /// </summary>
        public static IRpcServerBuilder ConfigureRuffles(this IRpcServerBuilder builder, System.Action<RufflesOptions> configureOptions)
        {
            builder.Services.Configure(configureOptions);
            return builder;
        }

        /// <summary>
        /// Configures Ruffles-specific options.
        /// </summary>
        public static IRpcClientBuilder ConfigureRuffles(this IRpcClientBuilder builder, System.Action<RufflesOptions> configureOptions)
        {
            builder.Services.Configure(configureOptions);
            return builder;
        }
    }

    /// <summary>
    /// Ruffles-specific configuration options.
    /// </summary>
    public class RufflesOptions
    {
        /// <summary>
        /// Gets or sets the challenge difficulty for connection security.
        /// </summary>
        public int ChallengeDifficulty { get; set; } = 0;

        /// <summary>
        /// Gets or sets the heartbeat delay in milliseconds.
        /// </summary>
        public int HeartbeatDelayMs { get; set; } = 5000;

        /// <summary>
        /// Gets or sets the handshake timeout in milliseconds.
        /// </summary>
        public int HandshakeTimeoutMs { get; set; } = 5000;

        /// <summary>
        /// Gets or sets the connection request timeout in milliseconds.
        /// </summary>
        public int ConnectionRequestTimeoutMs { get; set; } = 5000;

        /// <summary>
        /// Gets or sets the maximum buffer size.
        /// </summary>
        public int MaxBufferSize { get; set; } = 1024 * 1024; // 1MB

        /// <summary>
        /// Gets or sets the minimum MTU size.
        /// </summary>
        public int MinimumMTU { get; set; } = 512;

        /// <summary>
        /// Gets or sets the maximum MTU size.
        /// </summary>
        public int MaximumMTU { get; set; } = 4096;

        /// <summary>
        /// Gets or sets the reliability window size.
        /// </summary>
        public int ReliabilityWindowSize { get; set; } = 512;

        /// <summary>
        /// Gets or sets the maximum number of reliability resend attempts.
        /// </summary>
        public int ReliabilityMaxResendAttempts { get; set; } = 30;

        /// <summary>
        /// Gets or sets whether to enable timeout detection.
        /// </summary>
        public bool EnableTimeouts { get; set; } = true;

        /// <summary>
        /// Gets or sets the polling interval in milliseconds.
        /// </summary>
        public int PollingIntervalMs { get; set; } = 1;
    }
}