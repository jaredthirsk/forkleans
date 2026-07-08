using System;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Granville.Rpc.Protocol
{
    /// <summary>
    /// Computes deterministic contract hashes for grain interfaces.
    /// The hash covers the interface's declared public instance method signatures and is
    /// identical across processes for identical contracts; it changes whenever a method is
    /// added, removed, renamed, or its signature altered. Inherited grain interfaces are
    /// hashed via their own manifest entries.
    /// </summary>
    public static class RpcInterfaceContractHasher
    {
        /// <summary>
        /// Computes the contract hash for the given grain interface type.
        /// </summary>
        public static string ComputeHash(Type interfaceType)
        {
            if (interfaceType is null) throw new ArgumentNullException(nameof(interfaceType));
            if (!interfaceType.IsInterface) throw new ArgumentException($"Type {interfaceType.FullName} is not an interface.", nameof(interfaceType));

            // Canonical, ordering-independent form: one signature string per declared method,
            // ordinally sorted. Interface Type.GetMethods returns declared methods only.
            var signatures = interfaceType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(GetCanonicalSignature)
                .OrderBy(s => s, StringComparer.Ordinal);

            var canonical = string.Join("\n", signatures);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            return Convert.ToHexString(hash);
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
