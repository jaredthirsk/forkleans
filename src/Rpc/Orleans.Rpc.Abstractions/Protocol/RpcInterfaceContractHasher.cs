using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Orleans;

namespace Granville.Rpc.Protocol
{
    /// <summary>
    /// Computes deterministic contract hashes for grain interfaces.
    /// The hash covers the interface's full public instance method surface — declared and
    /// inherited — plus the <c>[GenerateSerializer]</c> member layout (<c>[Id]</c> → member
    /// type) of every data type reachable from those method signatures, including enums.
    /// It is identical across processes for identical contracts and changes whenever a
    /// method is added, removed, renamed, or its signature altered — anywhere in the
    /// inheritance chain — or when a referenced DTO's serialized field layout changes.
    /// </summary>
    public static class RpcInterfaceContractHasher
    {
        /// <summary>
        /// Computes the contract hash for the given grain interface type.
        /// </summary>
        public static string ComputeHash(Type interfaceType)
        {
            var canonical = ComputeCanonicalContract(interfaceType);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            return Convert.ToHexString(hash);
        }

        /// <summary>
        /// Builds the canonical contract text that <see cref="ComputeHash"/> hashes.
        /// Public for diagnostics: when two peers disagree on a hash, diffing their
        /// canonical contracts pinpoints exactly what drifted.
        /// </summary>
        public static string ComputeCanonicalContract(Type interfaceType)
        {
            if (interfaceType is null) throw new ArgumentNullException(nameof(interfaceType));
            if (!interfaceType.IsInterface) throw new ArgumentException($"Type {interfaceType.FullName} is not an interface.", nameof(interfaceType));

            // Full method surface: declared methods plus every method inherited from base
            // interfaces, so a breaking change to a base contract changes the derived hash
            // even when the base interface is not independently registered and validated.
            var methods = EnumerateContractMethods(interfaceType);

            // Canonical, ordering-independent form: one signature string per method,
            // ordinally sorted, followed by the serializer schema of reachable data types.
            var signatures = methods
                .Select(GetCanonicalSignature)
                .OrderBy(s => s, StringComparer.Ordinal);

            var builder = new StringBuilder();
            builder.Append(string.Join("\n", signatures));

            foreach (var schema in ComputeDataSchemas(methods))
            {
                builder.Append('\n').Append(schema);
            }

            return builder.ToString();
        }

        private static IReadOnlyList<MethodInfo> EnumerateContractMethods(Type interfaceType)
        {
            const BindingFlags declared = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            return interfaceType.GetMethods(declared)
                .Concat(interfaceType.GetInterfaces().SelectMany(i => i.GetMethods(declared)))
                .ToArray();
        }

        private static string GetCanonicalSignature(MethodInfo method)
        {
            var builder = new StringBuilder();
            builder.Append(GetTypeName(method.ReturnType));
            builder.Append(' ');
            builder.Append(method.Name);
            if (method.IsGenericMethodDefinition)
            {
                builder.Append('`').Append(method.GetGenericArguments().Length);
            }

            builder.Append('(');
            var parameters = method.GetParameters();
            for (var i = 0; i < parameters.Length; i++)
            {
                if (i > 0) builder.Append(',');
                builder.Append(GetTypeName(parameters[i].ParameterType));
            }

            builder.Append(')');
            return builder.ToString();
        }

        /// <summary>
        /// Emits one canonical schema line per <c>[GenerateSerializer]</c> type or enum
        /// reachable from the given method signatures (through generic arguments, arrays and
        /// DTO members, transitively). Method signatures alone are blind to DTO field-layout
        /// changes — the most common versioning skew — so the layout is hashed too.
        /// </summary>
        private static IEnumerable<string> ComputeDataSchemas(IReadOnlyList<MethodInfo> methods)
        {
            var visited = new HashSet<Type>();
            var schemas = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var method in methods)
            {
                VisitDataType(method.ReturnType, visited, schemas);
                foreach (var parameter in method.GetParameters())
                {
                    VisitDataType(parameter.ParameterType, visited, schemas);
                }
            }

            return schemas;
        }

        private static void VisitDataType(Type type, HashSet<Type> visited, SortedSet<string> schemas)
        {
            if (type.HasElementType)
            {
                VisitDataType(type.GetElementType()!, visited, schemas);
                return;
            }

            if (type.IsGenericParameter || !visited.Add(type)) return;

            if (type.IsGenericType)
            {
                foreach (var argument in type.GetGenericArguments())
                {
                    VisitDataType(argument, visited, schemas);
                }
            }

            if (type.IsEnum)
            {
                // A renamed or renumbered enum member changes wire meaning without changing
                // any method signature; include the full name/value map.
                var underlying = Enum.GetUnderlyingType(type);
                var members = Enum.GetNames(type)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .Select(n => $"{n}={Convert.ChangeType(Enum.Parse(type, n), underlying)}");
                schemas.Add($"enum {GetTypeName(type)}:{GetTypeName(underlying)}{{{string.Join(",", members)}}}");
                return;
            }

            if (!type.IsDefined(typeof(GenerateSerializerAttribute), inherit: false)) return;

            const BindingFlags memberFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            var entries = new List<string>();
            for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
            {
                // [Id] spaces are per declaring type in Orleans, so key entries by level depth
                // to keep base and derived ids distinct without re-encoding the type name.
                var depth = Depth(type, current);
                foreach (var member in current.GetMembers(memberFlags))
                {
                    var id = member.GetCustomAttribute<IdAttribute>()?.Id;
                    if (id is null) continue;

                    var memberType = member switch
                    {
                        FieldInfo field => field.FieldType,
                        PropertyInfo property => property.PropertyType,
                        _ => null,
                    };
                    if (memberType is null) continue;

                    entries.Add($"{depth}.{id}:{GetTypeName(memberType)}");
                    VisitDataType(memberType, visited, schemas);
                }
            }

            entries.Sort(StringComparer.Ordinal);
            schemas.Add($"data {GetTypeName(type)}{{{string.Join(",", entries)}}}");

            static int Depth(Type leaf, Type current)
            {
                var depth = 0;
                for (var t = leaf; t != current; t = t!.BaseType) depth++;
                return depth;
            }
        }

        private static string GetTypeName(Type type)
        {
            // Generic parameters (e.g. T in a generic method) have no FullName; use their
            // position so the hash is independent of the parameter's declared name.
            if (type.IsGenericParameter) return $"!{type.GenericParameterPosition}";
            if (!type.IsGenericType) return type.FullName ?? type.Name;

            var definition = type.GetGenericTypeDefinition().FullName ?? type.Name;
            var arguments = type.GetGenericArguments().Select(GetTypeName);
            return $"{definition}[{string.Join(",", arguments)}]";
        }
    }
}
