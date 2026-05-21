using Microsoft.AspNetCore.Http;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Formatting.Compact.Reader;

namespace Serilog.AspNetCore.Ingestion;

class SerilogIngestionMiddleware
{
    readonly string? _originPropertyName;
    readonly string _endpointPath;
    readonly ILogger _log;
    readonly long? _eventBodyLimitBytes;
    readonly LoggingLevelSwitch? _clientLevelSwitch;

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
    }

    public async Task Invoke(HttpContext context, Func<Task> next)
    {
        if (context.Request.Path != _endpointPath)
        {
            await next();
            return;
        }

        var reader = new StreamReader(context.Request.Body);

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
                    var evt = LogEventReader.ReadFromString(line);

                    // TextException (from Compact.Reader) only exposes details via
                    // ToString(); its Message returns a fixed placeholder. Replace
                    // it with ClientSideException so structured enrichers like
                    // ExceptionDetail can access Message and StackTrace properly.
                    if (evt.Exception != null &&
                        evt.Exception.GetType().Name == "TextException")
                    {
                        evt = new LogEvent(
                            evt.Timestamp,
                            evt.Level,
                            new ClientSideException(evt.Exception.ToString()),
                            evt.MessageTemplate,
                            evt.Properties.Select(p => new LogEventProperty(p.Key, p.Value)));
                    }

                    if (_clientLevelSwitch == null || evt.Level >= _clientLevelSwitch.MinimumLevel)
                    {
                        if (_originPropertyName != null)
                            evt.RemovePropertyIfPresent(_originPropertyName);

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

        context.Response.StatusCode = 201;
        if (_clientLevelSwitch != null)
        {
            await context.Response.WriteAsync(
                "{\"MinimumLevelAccepted\":\"" + _clientLevelSwitch.MinimumLevel + "\"}");
        }
    }
}
