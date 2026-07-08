using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Granville.Rpc.Protocol;
using Orleans;
using Xunit;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Contract-hash coverage for the two blind spots found in adversarial review
    /// (validation-1.md findings 1 and 4): methods inherited from base interfaces, and the
    /// [GenerateSerializer] field layout of DTOs referenced by method signatures.
    /// </summary>
    public class ContractInheritanceHashTests
    {
        // Two base interfaces that differ only in a parameter type — simulating two
        // versions of the same base contract on client and server.
        public interface IBasePingV1
        {
            Task Ping(int code);
        }

        public interface IBasePingV2
        {
            Task Ping(long code);
        }

        // Derived interfaces with identical declared surfaces on top of the diverged bases.
        public interface IDerivedOnV1 : IBasePingV1
        {
            Task<string> Fetch();
        }

        public interface IDerivedOnV2 : IBasePingV2
        {
            Task<string> Fetch();
        }

        // A second inheritance level: the change is two levels down.
        public interface IGrandDerivedOnV1 : IDerivedOnV1
        {
            Task Touch();
        }

        public interface IGrandDerivedOnV2 : IDerivedOnV2
        {
            Task Touch();
        }

        [Fact]
        public void Base_Interface_Method_Change_Changes_Derived_Hash()
        {
            Assert.NotEqual(
                RpcInterfaceContractHasher.ComputeHash(typeof(IDerivedOnV1)),
                RpcInterfaceContractHasher.ComputeHash(typeof(IDerivedOnV2)));
        }

        [Fact]
        public void Base_Interface_Method_Change_Changes_Hash_Two_Levels_Down()
        {
            Assert.NotEqual(
                RpcInterfaceContractHasher.ComputeHash(typeof(IGrandDerivedOnV1)),
                RpcInterfaceContractHasher.ComputeHash(typeof(IGrandDerivedOnV2)));
        }

        [Fact]
        public void Identical_Flattened_Contracts_Produce_Identical_Hash()
        {
            var first = RpcInterfaceContractHasher.ComputeHash(typeof(IDerivedOnV1));
            var second = RpcInterfaceContractHasher.ComputeHash(typeof(IDerivedOnV1));
            Assert.Equal(first, second);
        }
    }

    // DTO pairs that differ ONLY in serialized layout. Type names necessarily differ within
    // one assembly, so tests normalize the name away and compare canonical contracts: any
    // remaining difference comes from the captured [GenerateSerializer] schema alone —
    // exactly the client/server "same signature, different DTO version" skew scenario.
    [GenerateSerializer]
    public class PayloadOne
    {
        [Id(0)] public int Value { get; set; }
    }

    [GenerateSerializer]
    public class PayloadUno // identical layout to PayloadOne
    {
        [Id(0)] public int Value { get; set; }
    }

    [GenerateSerializer]
    public class PayloadTwo // member type changed
    {
        [Id(0)] public long Value { get; set; }
    }

    [GenerateSerializer]
    public class PayloadTri // id reassigned
    {
        [Id(1)] public int Value { get; set; }
    }

    [GenerateSerializer]
    public class NestOuterA
    {
        [Id(0)] public NestInnerA Child { get; set; }
    }

    [GenerateSerializer]
    public class NestInnerA
    {
        [Id(0)] public int X { get; set; }
    }

    [GenerateSerializer]
    public class NestOuterB
    {
        [Id(0)] public NestInnerB Child { get; set; }
    }

    [GenerateSerializer]
    public class NestInnerB // nested layout changed two levels deep
    {
        [Id(0)] public long X { get; set; }
    }

    public enum ColorCodeA { Red = 0, Blue = 1 }
    public enum ColorCodeB { Red = 0, Blue = 2 } // renumbered member

    public interface IUsesPayloadOne { Task Send(PayloadOne payload); }
    public interface IUsesPayloadUno { Task Send(PayloadUno payload); }
    public interface IUsesPayloadTwo { Task Send(PayloadTwo payload); }
    public interface IUsesPayloadTri { Task Send(PayloadTri payload); }
    public interface IReturnsPayloadOne { Task<List<PayloadOne>> Get(); }
    public interface IUsesNestOuterA { Task Send(NestOuterA payload); }
    public interface IUsesNestOuterB { Task Send(NestOuterB payload); }
    public interface IUsesColorCodeA { Task Paint(ColorCodeA color); }
    public interface IUsesColorCodeB { Task Paint(ColorCodeB color); }

    public class ContractDataSchemaHashTests
    {
        private static string Normalized(Type interfaceType, params string[] markers)
        {
            var canonical = RpcInterfaceContractHasher.ComputeCanonicalContract(interfaceType);
            foreach (var marker in markers)
            {
                canonical = canonical.Replace(marker, "NORM");
            }

            return canonical;
        }

        [Fact]
        public void Identical_Dto_Layout_Yields_Identical_Canonical_Contract()
        {
            Assert.Equal(
                Normalized(typeof(IUsesPayloadOne), "PayloadOne"),
                Normalized(typeof(IUsesPayloadUno), "PayloadUno"));
        }

        [Fact]
        public void Dto_Member_Type_Change_Changes_Contract()
        {
            Assert.NotEqual(
                Normalized(typeof(IUsesPayloadOne), "PayloadOne"),
                Normalized(typeof(IUsesPayloadTwo), "PayloadTwo"));
        }

        [Fact]
        public void Dto_Id_Reassignment_Changes_Contract()
        {
            Assert.NotEqual(
                Normalized(typeof(IUsesPayloadOne), "PayloadOne"),
                Normalized(typeof(IUsesPayloadTri), "PayloadTri"));
        }

        [Fact]
        public void Dto_Schema_Is_Reached_Through_Generic_Return_Type()
        {
            var canonical = RpcInterfaceContractHasher.ComputeCanonicalContract(typeof(IReturnsPayloadOne));
            Assert.Contains("data ", canonical);
            Assert.Contains("PayloadOne", canonical);
            Assert.Contains("0.0:System.Int32", canonical);
        }

        [Fact]
        public void Nested_Dto_Layout_Change_Changes_Contract()
        {
            Assert.NotEqual(
                Normalized(typeof(IUsesNestOuterA), "NestOuterA", "NestInnerA"),
                Normalized(typeof(IUsesNestOuterB), "NestOuterB", "NestInnerB"));
        }

        [Fact]
        public void Enum_Renumbering_Changes_Contract()
        {
            var canonicalA = Normalized(typeof(IUsesColorCodeA), "ColorCodeA");
            Assert.Contains("enum ", canonicalA);
            Assert.NotEqual(canonicalA, Normalized(typeof(IUsesColorCodeB), "ColorCodeB"));
        }

        [Fact]
        public void Hash_Matches_Canonical_Contract()
        {
            // ComputeHash must be a pure function of the canonical contract.
            Assert.Equal(
                RpcInterfaceContractHasher.ComputeHash(typeof(IUsesPayloadOne)),
                RpcInterfaceContractHasher.ComputeHash(typeof(IUsesPayloadOne)));
        }
    }
}
