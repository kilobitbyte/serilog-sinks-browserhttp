using System.IO.Compression;
using Microsoft.AspNetCore.Http;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;

namespace Serilog.AspNetCore.Ingestion;

class SerilogIngestionMiddleware
{
    readonly string? _originPropertyName;
    readonly string _endpointPath;
    readonly ILogger _log;
    readonly long? _eventBodyLimitBytes;
    readonly LoggingLevelSwitch? _clientLevelSwitch;
    readonly IReadOnlyList<string>? _allowedSourceContexts;
    readonly IReadOnlyList<string>? _blockedSourceContexts;

    public SerilogIngestionMiddleware(SerilogIngestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _endpointPath = options.EndpointPath ?? throw new ArgumentException("An ingestion endpoint must be specified.");

        _log = options.Logger ?? Log.Logger;
        if (options.OriginPropertyName != null)
        {
            _originPropertyName = options.OriginPropertyName;
            _log = _log.ForContext(_originPropertyName, "Client");
        }

        _eventBodyLimitBytes = options.EventBodyLimitBytes;
        _clientLevelSwitch = options.ClientLevelSwitch;
        _allowedSourceContexts = options.AllowedSourceContexts;
        _blockedSourceContexts = options.BlockedSourceContexts;
    }

    public async Task Invoke(HttpContext context, Func<Task> next)
    {
        if (context.Request.Path != _endpointPath)
        {
            await next();
            return;
        }

        GZipStream? decompressionStream = null;
        try
        {
            var requestStream = context.Request.Body;
            if (IsGzipEncoded(context.Request))
            {
                decompressionStream = new GZipStream(context.Request.Body, CompressionMode.Decompress, leaveOpen: true);
                requestStream = decompressionStream;
            }

            using var reader = new StreamReader(requestStream);

            var line = await reader.ReadLineAsync();
            while (line != null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (_eventBodyLimitBytes.HasValue && line.Length > _eventBodyLimitBytes.Value)
                    {
                        var startToLog = (int)Math.Min(_eventBodyLimitBytes.Value, 1024);
                        var prefix = line[..startToLog];
                        SelfLog.WriteLine(
                            "Dropping oversize event from {0} of {1} chars: {2}",
                            context.Connection.RemoteIpAddress, line.Length, prefix);
                        line = await reader.ReadLineAsync();
                        continue;
                    }

                    try
                    {
                        var evt = ClefEventParser.Parse(line);
                        if (ShouldDropForSourceContext(evt))
                        {
                            line = await reader.ReadLineAsync();
                            continue;
                        }

                        if (_clientLevelSwitch == null || evt.Level >= _clientLevelSwitch.MinimumLevel)
                        {
                            if (_originPropertyName != null)
                            {
                                evt.RemovePropertyIfPresent(_originPropertyName);
                            }

                            _log.Write(evt);
                        }
                    }
                    catch (Exception ex)
                    {
                        SelfLog.WriteLine(
                            "Failed to deserialize event from {0}: {1}",
                            context.Connection.RemoteIpAddress, ex);
                    }
                }

                line = await reader.ReadLineAsync();
            }
        }
        finally
        {
            if (decompressionStream != null)
            {
                await decompressionStream.DisposeAsync();
            }
        }

        context.Response.StatusCode = StatusCodes.Status201Created;
        if (_clientLevelSwitch != null)
        {
            await context.Response.WriteAsync(
                "{\"MinimumLevelAccepted\":\"" + _clientLevelSwitch.MinimumLevel + "\"}");
        }
    }

    bool ShouldDropForSourceContext(LogEvent evt)
    {
        var hasSourceContext = evt.Properties.TryGetValue("SourceContext", out var value) &&
                               value is ScalarValue { Value: string sourceContextValue };
        var sourceContext = hasSourceContext ? (string?)((ScalarValue)value!).Value : null;

        if (_allowedSourceContexts is { Count: > 0 })
        {
            if (sourceContext == null || !MatchesAnyPrefix(sourceContext, _allowedSourceContexts))
            {
                return true;
            }
        }

        return sourceContext != null &&
               _blockedSourceContexts is { Count: > 0 } &&
               MatchesAnyPrefix(sourceContext, _blockedSourceContexts);
    }

    static bool IsGzipEncoded(HttpRequest request)
    {
        return request.Headers.ContentEncoding.Any(value => string.Equals(value, "gzip", StringComparison.OrdinalIgnoreCase));
    }

    static bool MatchesAnyPrefix(string sourceContext, IReadOnlyList<string> prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (!string.IsNullOrWhiteSpace(prefix) && sourceContext.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
