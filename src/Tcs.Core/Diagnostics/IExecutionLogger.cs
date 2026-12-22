using System.Collections.Generic;

namespace Tcs.Core.Diagnostics;

public enum LogEventLevel
{
    Information,
    Warning,
    Error
}

/// <summary>
/// Technology-independent structured execution logger abstraction.
/// Implementations (e.g. Serilog in <c>Tcs.Infrastructure</c>) must mask sensitive properties.
/// </summary>
public interface IExecutionLogger
{
    void Log(
        LogEventLevel level,
        string messageTemplate,
        IReadOnlyDictionary<string, string?>? properties = null);
}

public sealed class NullExecutionLogger : IExecutionLogger
{
    public static readonly NullExecutionLogger Instance = new();

    private NullExecutionLogger()
    {
    }

    public void Log(
        LogEventLevel level,
        string messageTemplate,
        IReadOnlyDictionary<string, string?>? properties = null)
    {
        // Intentionally no-op for tests or headless calls without logging configured.
    }
}
