// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using BenchmarkDotNet.Running;

namespace Granville.Rpc.Security.Benchmarks;

internal static class Program
{
    private static void Main(string[] args) =>
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
}
