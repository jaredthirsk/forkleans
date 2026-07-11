using System.Runtime.CompilerServices;

// Test access to internals (RpcConnectionManager, OutsideRpcClient.ComputeReconnectDelay,
// RpcClientOptionsValidator, ...). Assemblies are unsigned, so no public key is required.
[assembly: InternalsVisibleTo("Granville.Rpc.Tests")]
