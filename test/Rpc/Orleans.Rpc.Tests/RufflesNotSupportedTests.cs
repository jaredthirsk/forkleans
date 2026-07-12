using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using Granville.Rpc.Hosting;
using Granville.Rpc.Transport.Ruffles;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Regression coverage for WP-C-1 Finding 3: the Ruffles transport cannot currently complete a
    /// handshake for real RPC traffic (blocked on a Ruffles 11.1.9 library defect - see
    /// <see cref="TransportStressTests.Ruffles_Many_Concurrent_Clients_Exchange_Messages_While_Connections_Churn"/>'s
    /// skip reason). Rather than let a consumer discover that via a silently hung handshake,
    /// <c>UseRuffles()</c> now fails fast and loudly at registration time. These tests pin that
    /// behavior down for both the server and client builders.
    /// </summary>
    public class RufflesNotSupportedTests
    {
        [Fact]
        public void UseRuffles_On_Server_Builder_Throws_NotSupportedException()
        {
            using var host = Host.CreateDefaultBuilder().UseOrleansRpcStandalone(rpc =>
            {
                rpc.ConfigureEndpoint(0);
                var ex = Assert.Throws<NotSupportedException>(() => rpc.UseRuffles());
                Assert.Contains("Ruffles", ex.Message, StringComparison.Ordinal);
                Assert.Contains("UseLiteNetLib", ex.Message, StringComparison.Ordinal);
            }).Build();
        }

        [Fact]
        public void UseRuffles_On_Client_Builder_Throws_NotSupportedException()
        {
            using var host = Host.CreateDefaultBuilder().UseOrleansRpcClientStandalone(rpc =>
            {
                rpc.ConnectTo("127.0.0.1", 0);
                var ex = Assert.Throws<NotSupportedException>(() => rpc.UseRuffles());
                Assert.Contains("Ruffles", ex.Message, StringComparison.Ordinal);
                Assert.Contains("UseLiteNetLib", ex.Message, StringComparison.Ordinal);
            }).Build();
        }
    }
}
