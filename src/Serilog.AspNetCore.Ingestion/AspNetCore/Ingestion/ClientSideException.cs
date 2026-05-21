namespace Serilog.AspNetCore.Ingestion;

/// <summary>
/// Wraps a client-side exception text so that structured exception properties
/// (Message, StackTrace) are properly populated for server-side enrichers.
/// <see cref="Serilog.Formatting.Compact.Reader"/> deserializes exceptions as
/// <c>TextException</c> whose <c>Message</c> returns a fixed placeholder string.
/// This class parses the original text to expose meaningful properties.
/// </summary>
class ClientSideException : Exception
{
    readonly string _fullText;
    readonly string? _stackTrace;

    public ClientSideException(string fullText)
        : base(ExtractMessage(fullText))
    {
        _fullText = fullText;
        _stackTrace = ExtractStackTrace(fullText);
    }

    public override string? StackTrace => _stackTrace;

    public override string ToString() => _fullText;

    /// <summary>
    /// Extracts the message portion from a standard .NET exception string.
    /// E.g. "System.NullReferenceException: Object reference not set...\r\n   at ..."
    /// returns "System.NullReferenceException: Object reference not set..."
    /// </summary>
    static string ExtractMessage(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        // Find the first line that starts a stack trace
        var lines = text.Split('\n');
        var messageLines = new List<string>();

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("at ", StringComparison.Ordinal) ||
                trimmed.StartsWith("--- ", StringComparison.Ordinal))
                break;

            messageLines.Add(line.TrimEnd('\r'));
        }

        return messageLines.Count > 0
            ? string.Join(Environment.NewLine, messageLines).Trim()
            : text;
    }

    /// <summary>
    /// Extracts the stack trace portion (lines starting with "   at ").
    /// </summary>
    static string? ExtractStackTrace(string text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        var lines = text.Split('\n');
        var traceLines = new List<string>();
        var inTrace = false;

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("at ", StringComparison.Ordinal) ||
                trimmed.StartsWith("--- ", StringComparison.Ordinal))
            {
                inTrace = true;
            }

            if (inTrace)
            {
                traceLines.Add(line.TrimEnd('\r'));
            }
        }

        return traceLines.Count > 0
            ? string.Join(Environment.NewLine, traceLines)
            : null;
    }
}
