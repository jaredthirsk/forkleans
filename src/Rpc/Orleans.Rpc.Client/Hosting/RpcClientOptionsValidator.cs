using System;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime;
using Granville.Rpc.Configuration;

namespace Granville.Rpc.Hosting
{
    /// <summary>
    /// Validates <see cref="RpcClientOptions"/> (including the nested
    /// <see cref="RpcReconnectionOptions"/>) when the RPC client is constructed, so that a
    /// misconfiguration fails fast with a clear message instead of degrading at runtime —
    /// e.g. a <see cref="RpcReconnectionOptions.JitterFactor"/> of 1.0 or more silently
    /// collapses every backoff delay to zero, producing a self-inflicted reconnect storm.
    /// </summary>
    internal sealed class RpcClientOptionsValidator : IConfigurationValidator
    {
        private readonly RpcClientOptions _options;

        public RpcClientOptionsValidator(IOptions<RpcClientOptions> options)
        {
            _options = options.Value;
        }

        public void ValidateConfiguration()
        {
            try
            {
                Protocol.RpcObserverId.ValidateClientId(_options.ClientId);
            }
            catch (ArgumentException exception)
            {
                throw new OrleansConfigurationException(
                    $"{nameof(RpcClientOptions)}.{nameof(RpcClientOptions.ClientId)} is invalid: {exception.Message}",
                    exception);
            }

            if (_options.ConnectionTimeoutMs <= 0)
            {
                throw new OrleansConfigurationException(
                    $"{nameof(RpcClientOptions)}.{nameof(RpcClientOptions.ConnectionTimeoutMs)} must be greater than 0; got {_options.ConnectionTimeoutMs}.");
            }

            if (_options.RequestTimeoutMs <= 0)
            {
                throw new OrleansConfigurationException(
                    $"{nameof(RpcClientOptions)}.{nameof(RpcClientOptions.RequestTimeoutMs)} must be greater than 0; got {_options.RequestTimeoutMs}.");
            }

            if (_options.MaxRetryAttempts < 0)
            {
                throw new OrleansConfigurationException(
                    $"{nameof(RpcClientOptions)}.{nameof(RpcClientOptions.MaxRetryAttempts)} must be 0 or greater; got {_options.MaxRetryAttempts}.");
            }

            if (_options.RetryDelayMs < 0)
            {
                throw new OrleansConfigurationException(
                    $"{nameof(RpcClientOptions)}.{nameof(RpcClientOptions.RetryDelayMs)} must be 0 or greater; got {_options.RetryDelayMs}.");
            }

            if (_options.MaxPendingObserverCallbacks <= 0)
            {
                throw new OrleansConfigurationException(
                    $"{nameof(RpcClientOptions)}.{nameof(RpcClientOptions.MaxPendingObserverCallbacks)} must be greater than 0; got {_options.MaxPendingObserverCallbacks}.");
            }

            ValidateReconnection(_options.Reconnection);
        }

        private static void ValidateReconnection(RpcReconnectionOptions reconnection)
        {
            const string prefix = nameof(RpcClientOptions) + "." + nameof(RpcClientOptions.Reconnection);

            if (reconnection is null)
            {
                throw new OrleansConfigurationException($"{prefix} must not be null.");
            }

            if (reconnection.InitialDelayMs < 0)
            {
                throw new OrleansConfigurationException(
                    $"{prefix}.{nameof(RpcReconnectionOptions.InitialDelayMs)} must be 0 or greater; got {reconnection.InitialDelayMs}.");
            }

            if (reconnection.MaxDelayMs < 0)
            {
                throw new OrleansConfigurationException(
                    $"{prefix}.{nameof(RpcReconnectionOptions.MaxDelayMs)} must be 0 or greater; got {reconnection.MaxDelayMs}.");
            }

            if (!(reconnection.BackoffMultiplier >= 1.0))
            {
                // Also rejects NaN. Below 1.0 the "backoff" shrinks toward a zero-delay hot
                // loop; above it the MaxDelayMs cap bounds growth.
                throw new OrleansConfigurationException(
                    $"{prefix}.{nameof(RpcReconnectionOptions.BackoffMultiplier)} must be 1.0 or greater; got {reconnection.BackoffMultiplier}.");
            }

            if (!(reconnection.JitterFactor >= 0.0 && reconnection.JitterFactor < 1.0))
            {
                // Also rejects NaN. At 1.0 or above the jitter multiplier's lower bound goes
                // negative and the computed delay clamps to zero: attempts fire back-to-back,
                // which is exactly the reconnect storm jitter exists to prevent.
                throw new OrleansConfigurationException(
                    $"{prefix}.{nameof(RpcReconnectionOptions.JitterFactor)} must be in [0, 1); got {reconnection.JitterFactor}.");
            }

            if (reconnection.MaxAttempts < -1 || reconnection.MaxAttempts == 0)
            {
                throw new OrleansConfigurationException(
                    $"{prefix}.{nameof(RpcReconnectionOptions.MaxAttempts)} must be -1 (unlimited) or 1 or greater; got {reconnection.MaxAttempts}. " +
                    $"To disable reconnection, set {prefix}.{nameof(RpcReconnectionOptions.Enabled)} = false.");
            }
        }
    }
}
