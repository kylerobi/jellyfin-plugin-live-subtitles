using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.LiveSubtitles.Apps;

/// <summary>
/// Stands in front of one of Jellyfin's own services and passes every call on. Made at run time, so a Jellyfin update that adds
/// a method to the service doesn't break it.
/// </summary>
public class Wrapped<T> : DispatchProxy
    where T : class
{
    private T _inner = null!;
    private Func<T, MethodInfo, object?[], object?> _call = null!;

    /// <summary>Puts a wrapper in front of a service that Jellyfin has already registered.</summary>
    /// <param name="services">Jellyfin's services.</param>
    /// <param name="call">Gets the real service, the method and its arguments, and answers.</param>
    public static void Register(IServiceCollection services, Func<IServiceProvider, T, MethodInfo, object?[], object?> call)
    {
        var own = services.LastOrDefault(s => s.ServiceType == typeof(T) && !s.IsKeyedService);
        if (own is null || own.Lifetime != ServiceLifetime.Singleton)
        {
            return;
        }

        services.Remove(own);
        if (own.ImplementationInstance is T instance)
        {
            services.AddKeyedSingleton<T>((object)typeof(Wrapped<T>), instance);
        }
        else
        {
            // Registered on its own, so it's still disposed when Jellyfin stops.
            services.AddKeyedSingleton(typeof(Wrapped<T>), (provider, _) => (T)(own.ImplementationFactory?.Invoke(provider) ?? ActivatorUtilities.CreateInstance(provider, own.ImplementationType!)));
        }

        services.AddSingleton(provider =>
        {
            var inner = provider.GetRequiredKeyedService<T>(typeof(Wrapped<T>));
            var proxy = Create<T, Wrapped<T>>();
            var wrapped = (Wrapped<T>)(object)proxy;
            wrapped._inner = inner;
            wrapped._call = (real, method, arguments) => call(provider, real, method, arguments);
            return proxy;
        });
    }

    /// <summary>Calls the real service.</summary>
    public static object? Pass(T inner, MethodInfo method, object?[] arguments)
    {
        try
        {
            return method.Invoke(inner, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _call(_inner, targetMethod!, args ?? []);
}
