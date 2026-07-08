// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using Granville.Rpc.Configuration;
using Granville.Rpc.Hosting;
using Granville.Rpc.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Shooter.ActionServer.Security;

/// <summary>
/// Extension methods for configuring token authentication on RPC transports.
/// </summary>
public static class TokenAuthExtensions
{
    /// <summary>
    /// Configures the RPC server to use token-based authentication without encryption.
    /// Must be called AFTER configuring the underlying transport (e.g., UseLiteNetLib()).
    /// </summary>
    /// <param name="builder">The RPC server builder.</param>
    /// <param name="configureOptions">Action to configure token auth options.</param>
    /// <returns>The builder for chaining.</returns>
    public static IRpcServerBuilder UseTokenAuthentication(
        this IRpcServerBuilder builder,
        Action<TokenAuthOptions> configureOptions)
    {
        var options = new TokenAuthOptions { IsServer = true };
        configureOptions(options);

        // Get the existing transport factory
        var serviceDescriptor = builder.Services.FirstOrDefault(d => d.ServiceType == typeof(IRpcTransportFactory));
        if (serviceDescriptor == null)
        {
            throw new InvalidOperationException(
                "No transport factory configured. Call UseLiteNetLib() or another transport method before UseTokenAuthentication().");
        }

        // Remove existing factory
        builder.Services.Remove(serviceDescriptor);

        // Create wrapper factory
        IRpcTransportFactory innerFactory;
        if (serviceDescriptor.ImplementationInstance != null)
        {
            innerFactory = (IRpcTransportFactory)serviceDescriptor.ImplementationInstance;
        }
        else if (serviceDescriptor.ImplementationFactory != null)
        {
            var factory = serviceDescriptor.ImplementationFactory;
            innerFactory = new DeferredTransportFactory(sp => (IRpcTransportFactory)factory(sp));
        }
        else
        {
            throw new InvalidOperationException("Cannot wrap transport factory - unsupported registration type.");
        }

        var wrappedFactory = new TokenAuthenticatedTransportFactory(innerFactory, options);
        builder.Services.AddSingleton<IRpcTransportFactory>(wrappedFactory);

        // Register options
        builder.Services.TryAddSingleton<IOptions<TokenAuthOptions>>(
            Microsoft.Extensions.Options.Options.Create(options));

        builder.Services.Configure<RpcTransportOptions>(opt =>
        {
            opt.TransportType = opt.TransportType + "+TokenAuth";
        });

        return builder;
    }

    /// <summary>
    /// Configures the RPC client to use token-based authentication without encryption.
    /// Must be called AFTER configuring the underlying transport (e.g., UseLiteNetLib()).
    /// </summary>
    /// <param name="builder">The RPC client builder.</param>
    /// <param name="configureOptions">Action to configure token auth options.</param>
    /// <returns>The builder for chaining.</returns>
    public static IRpcClientBuilder UseTokenAuthentication(
        this IRpcClientBuilder builder,
        Action<TokenAuthOptions> configureOptions)
    {
        var options = new TokenAuthOptions { IsServer = false };
        configureOptions(options);

        // Get the existing transport factory
        var serviceDescriptor = builder.Services.FirstOrDefault(d => d.ServiceType == typeof(IRpcTransportFactory));
        if (serviceDescriptor == null)
        {
            throw new InvalidOperationException(
                "No transport factory configured. Call UseLiteNetLib() or another transport method before UseTokenAuthentication().");
        }

        // Remove existing factory
        builder.Services.Remove(serviceDescriptor);

        // Create wrapper factory
        IRpcTransportFactory innerFactory;
        if (serviceDescriptor.ImplementationInstance != null)
        {
            innerFactory = (IRpcTransportFactory)serviceDescriptor.ImplementationInstance;
        }
        else if (serviceDescriptor.ImplementationFactory != null)
        {
            var factory = serviceDescriptor.ImplementationFactory;
            innerFactory = new DeferredTransportFactory(sp => (IRpcTransportFactory)factory(sp));
        }
        else
        {
            throw new InvalidOperationException("Cannot wrap transport factory - unsupported registration type.");
        }

        var wrappedFactory = new TokenAuthenticatedTransportFactory(innerFactory, options);
        builder.Services.AddSingleton<IRpcTransportFactory>(wrappedFactory);

        // Register options
        builder.Services.TryAddSingleton<IOptions<TokenAuthOptions>>(
            Microsoft.Extensions.Options.Options.Create(options));

        builder.Services.Configure<RpcTransportOptions>(opt =>
        {
            opt.TransportType = opt.TransportType + "+TokenAuth";
        });

        return builder;
    }
}

/// <summary>
/// Helper factory that defers inner factory resolution to runtime.
/// </summary>
internal class DeferredTransportFactory : IRpcTransportFactory
{
    private readonly Func<IServiceProvider, IRpcTransportFactory> _factoryResolver;

    public DeferredTransportFactory(Func<IServiceProvider, IRpcTransportFactory> factoryResolver)
    {
        _factoryResolver = factoryResolver;
    }

    public IRpcTransport CreateTransport(IServiceProvider serviceProvider)
    {
        var innerFactory = _factoryResolver(serviceProvider);
        return innerFactory.CreateTransport(serviceProvider);
    }
}
