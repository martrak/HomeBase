using System.Runtime.CompilerServices;

namespace Homebase.Host.Logging;

/// <summary>
/// Ported from Contactify: prefixes each message with the calling method and line. Never pass calendar
/// content (titles, notes, names, file contents) or emails above Debug.
/// </summary>
public interface ICallSiteLogger<T>
{
    void LogDebug(string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);
    void LogDebug(string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);

    void LogInformation(string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);
    void LogInformation(string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);

    void LogWarning(string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);
    void LogWarning(string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);
    void LogWarning(Exception ex, string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);
    void LogWarning(Exception ex, string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);

    void LogError(string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);
    void LogError(string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);
    void LogError(Exception ex, string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);
    void LogError(Exception ex, string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0);

    IDisposable? BeginScope<TState>(TState state) where TState : notnull;
}

public sealed class CallSiteLogger<T>(ILogger<T> inner) : ICallSiteLogger<T>
{
    private static string F(string method, int line, string message) => $"[{method}:{line}] {message}";

#pragma warning disable CA2254 // the template is the caller's, with the call site prefixed
    public void LogDebug(string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogDebug(F(method, line, message));
    public void LogDebug(string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogDebug(F(method, line, message), args);

    public void LogInformation(string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogInformation(F(method, line, message));
    public void LogInformation(string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogInformation(F(method, line, message), args);

    public void LogWarning(string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogWarning(F(method, line, message));
    public void LogWarning(string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogWarning(F(method, line, message), args);
    public void LogWarning(Exception ex, string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogWarning(ex, F(method, line, message));
    public void LogWarning(Exception ex, string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogWarning(ex, F(method, line, message), args);

    public void LogError(string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogError(F(method, line, message));
    public void LogError(string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogError(F(method, line, message), args);
    public void LogError(Exception ex, string message, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogError(ex, F(method, line, message));
    public void LogError(Exception ex, string message, object?[] args, [CallerMemberName] string method = "", [CallerLineNumber] int line = 0) => inner.LogError(ex, F(method, line, message), args);
#pragma warning restore CA2254

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
}
