using Serilog.Core;

namespace Serilog.AspNetCore.Ingestion;

public class SerilogIngestionOptions
{
    public string EndpointPath { get; set; } = "/ingest";
    public string? OriginPropertyName { get; set; } = "Origin";
    public ILogger? Logger { get; set; }
    public long? EventBodyLimitBytes { get; set; }
    public LoggingLevelSwitch? ClientLevelSwitch { get; set; }

    /// <summary>
    /// If set, only events whose SourceContext matches one of these prefixes will be forwarded.
    /// When empty/null, all events are forwarded.
    /// </summary>
    public IReadOnlyList<string>? AllowedSourceContexts { get; set; }

    /// <summary>
    /// If set, events whose SourceContext matches one of these prefixes will be dropped.
    /// Applied after AllowedSourceContexts.
    /// </summary>
    public IReadOnlyList<string>? BlockedSourceContexts { get; set; }
}
