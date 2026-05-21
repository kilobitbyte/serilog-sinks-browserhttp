using System.IO.Compression;
using System.Net;
using System.Reflection;
using Microsoft.JSInterop;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace Serilog.Sinks.BrowserHttp.Tests;

public class BrowserHttpSinkTests
{
    [Fact]
    public async Task PostBatchAsync_EnableCompression_CompressesPayloadAndSetsHeaders()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            });

        using var httpClient = new HttpClient(handler);
        var sink = CreateSink(httpClient, enableCompression: true, maxRetries: 0);

        await InvokePostBatchAsync(sink, CreateLogEvent());

        Assert.IsType<HttpRequestMessage>(handler.LastRequest);
        Assert.Equal("application/vnd.serilog.clef", handler.LastContentType);
        Assert.Equal("gzip", Assert.Single(handler.LastContentEncodings));

        var compressedBytes = Assert.IsType<byte[]>(handler.LastContentBytes);
        using var compressedStream = new MemoryStream(compressedBytes);
        using var gzipStream = new GZipStream(compressedStream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzipStream);
        var payload = await reader.ReadToEndAsync();

        Assert.Contains("\"@mt\":\"Hello {Name}\"", payload);
        Assert.Contains("\"Name\":\"world\"", payload);
    }

    [Fact]
    public async Task PostBatchAsync_HttpRequestFails_RetriesUntilSuccess()
    {
        var handler = new StubHttpMessageHandler((_, attempt) =>
        {
            if (attempt == 1)
            {
                throw new HttpRequestException("transient failure");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        });

        using var httpClient = new HttpClient(handler);
        var sink = CreateSink(httpClient, enableCompression: false, maxRetries: 1);

        await InvokePostBatchAsync(sink, CreateLogEvent());

        Assert.Equal(2, handler.AttemptCount);
    }

    [Fact]
    public async Task BeaconInterop_Initialized_UsesJsRuntimeForQueueing()
    {
        var jsRuntime = new RecordingJsRuntime();

        await BeaconInterop.InitializeAsync(jsRuntime, "https://example.test/ingest");
        await BeaconInterop.EnqueueAsync("{\"@t\":\"2024-01-01T00:00:00Z\"}");

        Assert.Equal(2, jsRuntime.Invocations.Count);
        Assert.Equal("eval", jsRuntime.Invocations[0].Identifier);
        Assert.Equal("eval", jsRuntime.Invocations[1].Identifier);
        Assert.Contains("sendBeacon", Assert.IsType<string>(jsRuntime.Invocations[0].Arguments[0]!));
        Assert.Contains("__serilogBeaconQueue", Assert.IsType<string>(jsRuntime.Invocations[1].Arguments[0]!));
    }

    static object CreateSink(HttpClient httpClient, bool enableCompression, int maxRetries)
    {
        var assembly = typeof(LoggerConfigurationBrowserHttpExtensions).Assembly;
        var sinkType = assembly.GetType("Serilog.Sinks.BrowserHttp.BrowserHttpSink", throwOnError: true)!;
        var controlledSwitchType = assembly.GetType("Serilog.Sinks.BrowserHttp.ControlledLevelSwitch", throwOnError: true)!;
        var controlledSwitch = Activator.CreateInstance(controlledSwitchType, new object?[] { null })!;
        var constructor = sinkType.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            types:
            [
                typeof(HttpClient),
                typeof(string),
                typeof(long?),
                controlledSwitchType,
                typeof(bool),
                typeof(bool),
                typeof(int),
                typeof(int),
                typeof(TimeSpan?),
                typeof(int)
            ],
            modifiers: null);

        Assert.NotNull(constructor);

        return constructor.Invoke(
        [
            httpClient,
            "https://example.test/ingest",
            null,
            controlledSwitch,
            false,
            enableCompression,
            maxRetries,
            1000,
            TimeSpan.FromHours(1), // long period so batch loop doesn't fire during test
            100_000
        ]);
    }

    static Task InvokePostBatchAsync(object sink, LogEvent logEvent)
    {
        var method = sink.GetType().GetMethod("PostBatchAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        return Assert.IsAssignableFrom<Task>(method.Invoke(sink, [new[] { logEvent }, CancellationToken.None]));
    }

    static LogEvent CreateLogEvent()
    {
        var template = new MessageTemplateParser().Parse("Hello {Name}");
        return new LogEvent(
            DateTimeOffset.Parse("2024-01-01T00:00:00Z"),
            LogEventLevel.Information,
            exception: null,
            template,
            [new LogEventProperty("Name", new ScalarValue("world"))]);
    }

    sealed class StubHttpMessageHandler(Func<HttpRequestMessage, int, HttpResponseMessage> handler) : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, int, HttpResponseMessage> _handler = handler;

        public int AttemptCount { get; private set; }
        public HttpRequestMessage? LastRequest { get; private set; }
        public byte[]? LastContentBytes { get; private set; }
        public string? LastContentType { get; private set; }
        public IReadOnlyList<string> LastContentEncodings { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AttemptCount++;
            LastRequest = request;
            if (request.Content != null)
            {
                LastContentBytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                LastContentType = request.Content.Headers.ContentType?.MediaType;
                LastContentEncodings = request.Content.Headers.ContentEncoding.ToArray();
            }

            return _handler(request, AttemptCount);
        }
    }

    sealed class RecordingJsRuntime : IJSRuntime
    {
        public List<Invocation> Invocations { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Invocations.Add(new Invocation(identifier, args ?? []));
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Invocations.Add(new Invocation(identifier, args ?? []));
            return ValueTask.FromResult(default(TValue)!);
        }
    }

    sealed record Invocation(string Identifier, object?[] Arguments);
}
