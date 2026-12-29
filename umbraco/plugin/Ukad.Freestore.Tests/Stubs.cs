using System.Reflection;

namespace Ukad.Freestore.Tests;

/// <summary>
/// A stand-in for a large interface (<c>ICommerceApiClient</c>, Umbraco's <c>IUser</c>, ...) that records every
/// call and answers each member with its type's default, so a test spells out only the few members it cares
/// about. Property getters are named <c>get_Xxx</c>.
/// </summary>
public class StubProxy : DispatchProxy
{
    public Dictionary<string, Func<object?[], object?>> Handlers { get; } = new();

    public List<(string Method, object?[] Args)> Calls { get; } = new();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod!.Name;
        args ??= [];
        Calls.Add((name, args));

        return Handlers.TryGetValue(name, out var handler) ? handler(args) : DefaultFor(targetMethod.ReturnType);
    }

    private static object? DefaultFor(Type type)
    {
        if (type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var result = type.GetGenericArguments()[0];
            var value = result.IsValueType ? Activator.CreateInstance(result) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result).Invoke(null, [value]);
        }

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

public static class Stub
{
    public static (T Instance, StubProxy Stub) Of<T>() where T : class
    {
        var instance = DispatchProxy.Create<T, StubProxy>();
        return (instance, (StubProxy)(object)instance);
    }
}
