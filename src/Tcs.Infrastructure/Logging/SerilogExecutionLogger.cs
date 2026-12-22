using System;
using System.Collections.Generic;
using System.IO;
using Serilog;
using Serilog.Events;
using Tcs.Core.Diagnostics;
using Tcs.Core.Security;

namespace Tcs.Infrastructure.Logging;

/// <summary>
/// Serilog-backed structured execution logger that masks sensitive property keys and values
/// before writing to logs, per M6 security rules and Technology Stack v0.1.
/// </summary>
public sealed class SerilogExecutionLogger : IExecutionLogger
{
    private readonly ILogger _logger;

    public SerilogExecutionLogger(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static ILogger CreateFileLogger(string logDirectory)
    {
        if (string.IsNullOrWhiteSpace(logDirectory))
        {
            throw new ArgumentException("Log directory must not be empty.", nameof(logDirectory));
        }

        Directory.CreateDirectory(logDirectory);
        var path = Path.Combine(logDirectory, "tcs-automation-.log");

        return new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.File(
                path,
                rollingInterval: RollingInterval.Day,
                outputTemplate: "{Timestamp:O} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
            .CreateLogger();
    }

    public void Log(
        Tcs.Core.Diagnostics.LogEventLevel level,
        string messageTemplate,
        IReadOnlyDictionary<string, string?>? properties = null)
    {
        var contextLogger = _logger;
        if (properties is not null && properties.Count > 0)
        {
            var masked = SensitiveValueMasker.MaskDictionary(properties);
            foreach (var (key, value) in masked)
            {
                contextLogger = contextLogger.ForContext(key, value);
            }
        }

        var safeMessage = SensitiveValueMasker.MaskText(messageTemplate);
        var serilogLevel = level switch
        {
            Tcs.Core.Diagnostics.LogEventLevel.Information => Serilog.Events.LogEventLevel.Information,
            Tcs.Core.Diagnostics.LogEventLevel.Warning => Serilog.Events.LogEventLevel.Warning,
            Tcs.Core.Diagnostics.LogEventLevel.Error => Serilog.Events.LogEventLevel.Error,
            _ => Serilog.Events.LogEventLevel.Information
        };

        contextLogger.Write(serilogLevel, "{Message}", safeMessage);
    }
}
