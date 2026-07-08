// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

namespace Shooter.ActionServer.Services;

/// <summary>
/// Holder class that allows PSK callbacks to access ClusterSecurityService
/// after it's been initialized during application startup.
/// </summary>
/// <remarks>
/// This pattern is needed because PSK callbacks are configured during builder setup,
/// before the service provider is built and services are initialized.
/// </remarks>
public class ClusterSecurityServiceHolder
{
    /// <summary>
    /// Gets or sets the ClusterSecurityService instance.
    /// This is set during hosted service registration.
    /// </summary>
    public ClusterSecurityService? Service { get; set; }
}
