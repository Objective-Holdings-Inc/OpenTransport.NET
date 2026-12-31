using System;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTransport.Session.AspNetCore;

namespace OpenTransport.Session.Rest;

/// <summary>Registers what the OpenTransport REST binding needs from a service collection.</summary>
public static class RestServiceCollectionExtensions
{
    /// <summary>
    /// Registers the routing policy that selects a REST operation by path and method (OT-SES-800).
    /// The mapping methods throw without it. The generated <c>Add{Service}</c> calls this; a host that
    /// maps by hand calls it itself. Calling it again changes nothing.
    /// </summary>
    public static IServiceCollection AddOpenTransportRest(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, RestMatcherPolicy>());
        services.AddOpenTransportCors();
        return services;
    }
}
