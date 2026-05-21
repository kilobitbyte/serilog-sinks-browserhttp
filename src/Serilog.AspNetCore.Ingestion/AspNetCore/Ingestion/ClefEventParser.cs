using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Serilog.Events;
using Serilog.Parsing;

namespace Serilog.AspNetCore.Ingestion;

/// <summary>
/// Parses CLEF (Compact Log Event Format) JSON lines using System.Text.Json.
/// Replaces Serilog.Formatting.Compact.Reader (Newtonsoft.Json dependency).
/// </summary>
static class ClefEventParser
{
    static readonly MessageTemplateParser TemplateParser = new();

    const string TimestampField = "@t";
    const string MessageTemplateField = "@mt";
    const string MessageField = "@m";
    const string LevelField = "@l";
    const string ExceptionField = "@x";
    const string EventIdField = "@i";
    const string RenderingsField = "@r";
    const string TraceIdField = "@tr";
    const string SpanIdField = "@sp";

    static readonly HashSet<string> ReservedFields =
    [
        TimestampField,
        MessageTemplateField,
        MessageField,
        LevelField,
        ExceptionField,
        EventIdField,
        RenderingsField,
        TraceIdField,
        SpanIdField
    ];

    public static LogEvent Parse(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;

        var timestamp = DateTimeOffset.UtcNow;
        if (root.TryGetProperty(TimestampField, out var ts) &&
            ts.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTimestamp))
        {
            timestamp = parsedTimestamp;
        }

        string? templateText = null;
        if (root.TryGetProperty(MessageTemplateField, out var mt) && mt.ValueKind == JsonValueKind.String)
        {
            templateText = mt.GetString();
        }
        else if (root.TryGetProperty(MessageField, out var message) && message.ValueKind == JsonValueKind.String)
        {
            templateText = EscapeMessageTemplate(message.GetString() ?? string.Empty);
        }

        var messageTemplate = templateText != null
            ? TemplateParser.Parse(templateText)
            : new MessageTemplate(string.Empty, []);

        var level = LogEventLevel.Information;
        if (root.TryGetProperty(LevelField, out var lv) &&
            lv.ValueKind == JsonValueKind.String &&
            Enum.TryParse(lv.GetString(), ignoreCase: true, out LogEventLevel parsedLevel))
        {
            level = parsedLevel;
        }

        Exception? exception = null;
        if (root.TryGetProperty(ExceptionField, out var ex) && ex.ValueKind == JsonValueKind.String)
        {
            exception = new ClientSideException(ex.GetString() ?? string.Empty);
        }

        var properties = new List<LogEventProperty>();
        foreach (var property in root.EnumerateObject())
        {
            if (ReservedFields.Contains(property.Name))
            {
                continue;
            }

            properties.Add(new LogEventProperty(property.Name, ConvertToLogEventPropertyValue(property.Value)));
        }

        if (root.TryGetProperty(EventIdField, out var eid))
        {
            properties.Add(new LogEventProperty(EventIdField, ConvertToLogEventPropertyValue(eid)));
        }

        var traceId = default(ActivityTraceId);
        if (root.TryGetProperty(TraceIdField, out var tr) &&
            tr.ValueKind == JsonValueKind.String &&
            tr.GetString() is { Length: 32 } traceText)
        {
            traceId = ActivityTraceId.CreateFromString(traceText.AsSpan());
        }

        var spanId = default(ActivitySpanId);
        if (root.TryGetProperty(SpanIdField, out var sp) &&
            sp.ValueKind == JsonValueKind.String &&
            sp.GetString() is { Length: 16 } spanText)
        {
            spanId = ActivitySpanId.CreateFromString(spanText.AsSpan());
        }

        return new LogEvent(timestamp, level, exception, messageTemplate, properties, traceId, spanId);
    }

    static LogEventPropertyValue ConvertToLogEventPropertyValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => new ScalarValue(element.GetString()),
            JsonValueKind.Number when element.TryGetInt64(out var value) => new ScalarValue(value),
            JsonValueKind.Number => new ScalarValue(element.GetDouble()),
            JsonValueKind.True => new ScalarValue(true),
            JsonValueKind.False => new ScalarValue(false),
            JsonValueKind.Null => new ScalarValue(null),
            JsonValueKind.Array => new SequenceValue(element.EnumerateArray().Select(ConvertToLogEventPropertyValue).ToArray()),
            JsonValueKind.Object => new StructureValue(element.EnumerateObject().Select(static prop => new LogEventProperty(prop.Name, ConvertToLogEventPropertyValue(prop.Value)))),
            _ => new ScalarValue(element.GetRawText())
        };
    }

    static string EscapeMessageTemplate(string message)
    {
        return message.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);
    }
}
