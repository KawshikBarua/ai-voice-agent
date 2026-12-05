using System.Reflection;

namespace AiReceptionist.SecurityTests;

/// <summary>An interface stand-in: answers the members a test sets up, returns empty results for
/// the rest and records every call.</summary>
public class Fake : DispatchProxy
{
    public Dictionary<string, Func<object?[], object?>> Answers { get; } = new();
    public List<(string Method, object?[] Args)> Calls { get; } = new();

    public static (T Instance, Fake Control) Of<T>() where T : class
    {
        var instance = Create<T, Fake>();
        return (instance, (Fake)(object)instance);
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        args ??= [];
        Calls.Add((method!.Name, args));
        if (Answers.TryGetValue(method.Name, out var answer)) return answer(args);

        var type = method.ReturnType;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var result = type.GetGenericArguments()[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result)
                .Invoke(null, [result.IsValueType ? Activator.CreateInstance(result) : null]);
        }
        return type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
    }
}
