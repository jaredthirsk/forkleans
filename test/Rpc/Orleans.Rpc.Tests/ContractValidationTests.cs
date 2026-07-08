using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Granville.Rpc.Protocol;
using Xunit;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Unit tests for the per-interface contract hasher used in the handshake exchange.
    /// </summary>
    public class RpcInterfaceContractHasherTests
    {
        // Baseline contract.
        public interface IContractV1
        {
            Task<string> GetValue(int key);
            Task Update(string name, int count);
        }

        // Structurally identical to V1 but declared in a different order.
        public interface IContractV1Reordered
        {
            Task Update(string name, int count);
            Task<string> GetValue(int key);
        }

        // V1 plus an inserted method that sorts alphabetically before the others — under
        // ordinal dispatch this renumbered every following method.
        public interface IContractV2Insertion
        {
            Task<string> AardvarkFirst();
            Task<string> GetValue(int key);
            Task Update(string name, int count);
        }

        // V1 with a renamed method.
        public interface IContractRenamed
        {
            Task<string> GetValueRenamed(int key);
            Task Update(string name, int count);
        }

        // V1 with a changed parameter type.
        public interface IContractParamChanged
        {
            Task<string> GetValue(long key);
            Task Update(string name, int count);
        }

        // V1 with a changed return type.
        public interface IContractReturnChanged
        {
            Task<int> GetValue(int key);
            Task Update(string name, int count);
        }

        [Fact]
        public void Identical_Contract_Produces_Identical_Hash()
        {
            var first = RpcInterfaceContractHasher.ComputeHash(typeof(IContractV1));
            var second = RpcInterfaceContractHasher.ComputeHash(typeof(IContractV1));

            Assert.Equal(first, second);
            Assert.NotEmpty(first);
        }

        [Fact]
        public void Hash_Is_Independent_Of_Declaration_Order()
        {
            var declared = RpcInterfaceContractHasher.ComputeHash(typeof(IContractV1));
            var reordered = RpcInterfaceContractHasher.ComputeHash(typeof(IContractV1Reordered));

            Assert.Equal(declared, reordered);
        }

        [Fact]
        public void Method_Insertion_Changes_Hash()
        {
            var v1 = RpcInterfaceContractHasher.ComputeHash(typeof(IContractV1));
            var v2 = RpcInterfaceContractHasher.ComputeHash(typeof(IContractV2Insertion));

            Assert.NotEqual(v1, v2);
        }

        [Fact]
        public void Method_Rename_Changes_Hash()
        {
            Assert.NotEqual(
                RpcInterfaceContractHasher.ComputeHash(typeof(IContractV1)),
                RpcInterfaceContractHasher.ComputeHash(typeof(IContractRenamed)));
        }

        [Fact]
        public void Parameter_Type_Change_Changes_Hash()
        {
            Assert.NotEqual(
                RpcInterfaceContractHasher.ComputeHash(typeof(IContractV1)),
                RpcInterfaceContractHasher.ComputeHash(typeof(IContractParamChanged)));
        }

        [Fact]
        public void Return_Type_Change_Changes_Hash()
        {
            Assert.NotEqual(
                RpcInterfaceContractHasher.ComputeHash(typeof(IContractV1)),
                RpcInterfaceContractHasher.ComputeHash(typeof(IContractReturnChanged)));
        }

        [Fact]
        public void Non_Interface_Type_Is_Rejected()
        {
            Assert.Throws<ArgumentException>(() => RpcInterfaceContractHasher.ComputeHash(typeof(string)));
        }
    }

    /// <summary>
    /// Unit tests for handshake-time contract validation: mismatches must fail loudly and
    /// name the offending interfaces; interfaces known to only one side are ignored.
    /// </summary>
    public class RpcContractValidatorTests
    {
        private const string InterfaceId = "test.icontract";

        [Fact]
        public void Matching_Hashes_Pass()
        {
            var localType = typeof(RpcInterfaceContractHasherTests.IContractV1);
            var remote = new Dictionary<string, string>
            {
                [InterfaceId] = RpcInterfaceContractHasher.ComputeHash(localType)
            };
            var local = new Dictionary<string, Type> { [InterfaceId] = localType };

            RpcContractValidator.ValidateInterfaceContracts(remote, local);
        }

        [Fact]
        public void Mismatched_Hash_Throws_Naming_The_Interface()
        {
            var localType = typeof(RpcInterfaceContractHasherTests.IContractV1);
            var remoteHash = RpcInterfaceContractHasher.ComputeHash(
                typeof(RpcInterfaceContractHasherTests.IContractV2Insertion));

            var remote = new Dictionary<string, string> { [InterfaceId] = remoteHash };
            var local = new Dictionary<string, Type> { [InterfaceId] = localType };

            var exception = Assert.Throws<RpcContractMismatchException>(
                () => RpcContractValidator.ValidateInterfaceContracts(remote, local));

            Assert.Contains(InterfaceId, exception.Message);
            var mismatch = Assert.Single(exception.Mismatches);
            Assert.Equal(InterfaceId, mismatch.InterfaceTypeId);
            Assert.Equal(remoteHash, mismatch.RemoteHash);
            Assert.Equal(RpcInterfaceContractHasher.ComputeHash(localType), mismatch.LocalHash);
        }

        [Fact]
        public void Remote_Only_Interfaces_Are_Ignored()
        {
            var remote = new Dictionary<string, string> { ["server.only.interface"] = "AABBCC" };
            var local = new Dictionary<string, Type>
            {
                [InterfaceId] = typeof(RpcInterfaceContractHasherTests.IContractV1)
            };

            RpcContractValidator.ValidateInterfaceContracts(remote, local);
        }

        [Fact]
        public void Local_Only_Interfaces_Are_Ignored()
        {
            var remote = new Dictionary<string, string>();
            var local = new Dictionary<string, Type>
            {
                [InterfaceId] = typeof(RpcInterfaceContractHasherTests.IContractV1)
            };

            RpcContractValidator.ValidateInterfaceContracts(remote, local);
        }

        [Fact]
        public void BuildLocalInterfaceMap_Maps_All_Interfaces()
        {
            var map = RpcContractValidator.BuildLocalInterfaceMap(
                new[] { typeof(RpcInterfaceContractHasherTests.IContractV1) },
                _ => InterfaceId);

            Assert.Equal(typeof(RpcInterfaceContractHasherTests.IContractV1), map[InterfaceId]);
        }

        [Fact]
        public void BuildLocalInterfaceMap_Resolution_Failure_Fails_Closed()
        {
            // A swallowed resolution failure would silently exempt the interface from
            // validation ("not shared" == success), so it must propagate loudly instead.
            var exception = Assert.Throws<InvalidOperationException>(() =>
                RpcContractValidator.BuildLocalInterfaceMap(
                    new[] { typeof(RpcInterfaceContractHasherTests.IContractV1) },
                    _ => throw new NotSupportedException("resolver broken")));

            Assert.Contains(nameof(RpcInterfaceContractHasherTests.IContractV1), exception.Message);
            Assert.IsType<NotSupportedException>(exception.InnerException);
        }

        [Fact]
        public void Current_Protocol_Version_Passes()
        {
            RpcContractValidator.ValidateProtocolVersion(RpcProtocolVersion.Current, "server-1");
        }

        [Fact]
        public void Legacy_Protocol_Version_Is_Rejected()
        {
            var exception = Assert.Throws<RpcContractMismatchException>(
                () => RpcContractValidator.ValidateProtocolVersion(1, "server-1"));

            Assert.Contains("protocol version", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("server-1", exception.Message);
        }
    }

    /// <summary>
    /// Wire-shape regression: RpcRequest must not carry ordinal method identity. Method
    /// identity travels inside the serialized invokable, so interface evolution cannot
    /// renumber (and thereby misroute) methods.
    /// </summary>
    public class RpcRequestShapeTests
    {
        [Fact]
        public void RpcRequest_Has_No_Ordinal_Method_Identity()
        {
            var type = typeof(RpcRequest);

            Assert.Null(type.GetProperty("MethodId"));
            Assert.Null(type.GetProperty("ReturnTypeName"));
            Assert.Null(type.GetProperty("Arguments"));
            Assert.NotNull(type.GetProperty("InvokablePayload"));
        }
    }
}
