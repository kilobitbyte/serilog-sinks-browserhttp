namespace Serilog.Sinks.BrowserHttp;

class LoggingFailedException : Exception
{
    public LoggingFailedException(string message) : base(message) { }
}
