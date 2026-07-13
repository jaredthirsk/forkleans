# Granville RPC

Granville RPC is a UDP RPC layer for .NET 10 applications which uses the official
`Microsoft.Orleans.*` serialization and code-generation packages. Its services use keyed
dependency injection (`"rpc"`) so an application can run Granville RPC alongside a stock Orleans
client or silo in the same container.

This package is one component of the `Granville.Rpc.*` package set. Start with the
[HelloRpc sample](https://github.com/jaredthirsk/forkleans/tree/main/granville/samples/HelloRpc)
and review the current
[RPC documentation](https://github.com/jaredthirsk/forkleans/tree/main/src/Rpc/docs) before use.

Granville RPC is under active development toward a public alpha. Evaluate its documented
differences from Orleans and operational limitations before production deployment.
