using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

namespace Granville.Rpc
{
    /// <summary>
    /// Maps grain interface methods to the implementing class methods, replacing Orleans'
    /// internal <c>InterfaceToImplementationMappingCache</c> for the legacy
    /// <see cref="System.Collections.Generic.IAsyncEnumerable{T}"/> dispatch path in
    /// <see cref="RpcConnection"/> (slated for rework in ROADMAP 1.8).
    /// </summary>
    internal sealed class RpcInterfaceMethodMap
    {
        private readonly ConcurrentDictionary<(Type GrainClass, Type Interface), Dictionary<MethodInfo, MethodInfo>> _cache = new();

        /// <summary>
        /// Gets the interface-method → implementation-method map for the given grain class and
        /// interface (walking base interfaces the interface inherits from).
        /// </summary>
        public Dictionary<MethodInfo, MethodInfo> GetOrCreate(Type grainClass, Type interfaceType)
            => _cache.GetOrAdd((grainClass, interfaceType), static key => Build(key.GrainClass, key.Interface));

        private static Dictionary<MethodInfo, MethodInfo> Build(Type grainClass, Type interfaceType)
        {
            var result = new Dictionary<MethodInfo, MethodInfo>();
            AddMapping(result, grainClass, interfaceType);
            foreach (var baseInterface in interfaceType.GetInterfaces())
            {
                AddMapping(result, grainClass, baseInterface);
            }

            return result;

            static void AddMapping(Dictionary<MethodInfo, MethodInfo> result, Type grainClass, Type iface)
            {
                if (!iface.IsAssignableFrom(grainClass))
                {
                    return;
                }

                var mapping = grainClass.GetInterfaceMap(iface);
                for (var i = 0; i < mapping.InterfaceMethods.Length; i++)
                {
                    result[mapping.InterfaceMethods[i]] = mapping.TargetMethods[i];
                }
            }
        }
    }
}
