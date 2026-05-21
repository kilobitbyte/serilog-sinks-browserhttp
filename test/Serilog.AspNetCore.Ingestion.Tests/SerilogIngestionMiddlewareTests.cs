using System.IO.Compression;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Serilog.AspNetCore.Ingestion.Tests;

public class SerilogIngestionMiddlewareTests
{
    [Fact]
    public async Task Invoke_GzipPayload_ParsesClientExceptionAndWritesEvent()
    {
        var events = new List<LogEvent>();
        var options = new SerilogIngestionOptions
        {
            Logger = new LoggerConfiguration().WriteTo.Sink(new CollectingSink(events)).CreateLogger()
        };

        var middleware = CreateMiddleware(options);
        var context = CreateHttpContext(
            "/ingest",
            "{\"@t\":\"2024-01-01T00:00:00Z\",\"@mt\":\"Hello\",\"@x\":\"boom\",\"SourceContext\":\"MyApp.Component\"}\n",
            gzip: true);

        await InvokeMiddlewareAsync(middleware, context);

        var logEvent = Assert.Single(events);
        Assert.Equal("ClientSideException", logEvent.Exception?.GetType().Name);
        Assert.Equal("MyApp.Component", ((ScalarValue)logEvent.Properties["SourceContext"]).Value);
        Assert.Equal(StatusCodes.Status201Created, context.Response.StatusCode);
    }

    [Fact]
    public async Task Invoke_SourceContextFilters_AllowAndBlockPrefixes()
    {
        var events = new List<LogEvent>();
        var options = new SerilogIngestionOptions
        {
            Logger = new LoggerConfiguration().WriteTo.Sink(new CollectingSink(events)).CreateLogger(),
            AllowedSourceContexts = ["MyApp"],
            BlockedSourceContexts = ["MyApp.Noisy"]
        };

        var middleware = CreateMiddleware(options);
        var context = CreateHttpContext(
            "/ingest",
            string.Join('\n',
            [
                "{\"@t\":\"2024-01-01T00:00:00Z\",\"@mt\":\"Allowed\",\"SourceContext\":\"MyApp.Component\"}",
                "{\"@t\":\"2024-01-01T00:00:00Z\",\"@mt\":\"Blocked\",\"SourceContext\":\"MyApp.Noisy.Component\"}",
                "{\"@t\":\"2024-01-01T00:00:00Z\",\"@mt\":\"Other\",\"SourceContext\":\"OtherApp.Component\"}",
                "{\"@t\":\"2024-01-01T00:00:00Z\",\"@mt\":\"MissingSourceContext\"}"
            ]) + "\n",
            gzip: false);

        await InvokeMiddlewareAsync(middleware, context);

        var logEvent = Assert.Single(events);
        Assert.Equal("Allowed", logEvent.MessageTemplate.Text);
    }

    [Fact]
    public void ClefEventParser_Parse_CreatesActivityIdsAndClientException()
    {
        const string line = "{\"@t\":\"2024-01-01T00:00:00Z\",\"@mt\":\"Hello {Name}\",\"Name\":\"world\",\"@x\":\"boom\",\"@tr\":\"0123456789abcdef0123456789abcdef\",\"@sp\":\"0123456789abcdef\"}";

        var parserType = typeof(SerilogIngestionOptions).Assembly.GetType("Serilog.AspNetCore.Ingestion.ClefEventParser", throwOnError: true)!;
        var parseMethod = parserType.GetMethod("Parse", BindingFlags.Static | BindingFlags.Public)!;

        var logEvent = Assert.IsType<LogEvent>(parseMethod.Invoke(null, [line]));

        Assert.Equal("ClientSideException", logEvent.Exception?.GetType().Name);
        Assert.Equal("Hello {Name}", logEvent.MessageTemplate.Text);
        Assert.Equal("world", ((ScalarValue)logEvent.Properties["Name"]).Value);
        Assert.NotEqual(default, logEvent.TraceId);
        Assert.NotEqual(default, logEvent.SpanId);
    }

    static object CreateMiddleware(SerilogIngestionOptions options)
    {
        var middlewareType = typeof(SerilogIngestionOptions).Assembly.GetType("Serilog.AspNetCore.Ingestion.SerilogIngestionMiddleware", throwOnError: true)!;
        return Activator.CreateInstance(middlewareType, [options])!;
    }

    static Task InvokeMiddlewareAsync(object middleware, HttpContext context)
    {
        var invokeMethod = middleware.GetType().GetMethod("Invoke", BindingFlags.Instance | BindingFlags.Public)!;
        return Assert.IsAssignableFrom<Task>(invokeMethod.Invoke(middleware, [context, () => Task.CompletedTask]));
    }

    static DefaultHttpContext CreateHttpContext(string path, string payload, bool gzip)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        if (gzip)
        {
            using var output = new MemoryStream();
            using (var gzipStream = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            using (var writer = new StreamWriter(gzipStream))
            {
                writer.Write(payload);
            }

            output.Position = 0;
            context.Request.Body = new MemoryStream(output.ToArray());
            context.Request.Headers.ContentEncoding = "gzip";
        }
        else
        {
            context.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(payload));
        }

        return context;
    }

    sealed class CollectingSink(List<LogEvent> events) : ILogEventSink
    {
        readonly List<LogEvent> _events = events;

        public void Emit(LogEvent logEvent) => _events.Add(logEvent);
    }
}
