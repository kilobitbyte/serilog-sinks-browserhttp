// Copyright 2016-2018 Serilog Contributors
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Formatting.Compact;
using Serilog.Formatting.Json;

namespace Serilog.Sinks.BrowserHttp;

/// <summary>
/// Sends log events to an HTTP endpoint in batches using the CLEF format.
/// Uses <see cref="Channel{T}"/> and <see cref="PeriodicTimer"/> for
/// WASM-safe async batching — no PeriodicBatching dependency, no Monitor,
/// no System.Threading.Timer.
/// </summary>
sealed class BrowserHttpSink : ILogEventSink, IDisposable
{
    public const int DefaultBatchPostingLimit = 1000;
    public static readonly TimeSpan DefaultPeriod = TimeSpan.FromSeconds(2);
    public const int DefaultQueueSizeLimit = 100_000;

    static readonly TimeSpan RequiredLevelCheckInterval = TimeSpan.FromMinutes(2);
    static readonly JsonValueFormatter JsonValueFormatter = new();

    readonly string _endpointUrl;
    readonly long? _eventBodyLimitBytes;
    readonly HttpClient _httpClient;
    readonly bool _disposeHttpClient;
    readonly bool _enableCompression;
    readonly int _maxRetries;
    readonly int _batchSizeLimit;

    readonly Channel<LogEvent> _channel;
    readonly CancellationTokenSource _cts = new();
    readonly Task _batchLoop;

    DateTime _nextRequiredLevelCheckUtc = DateTime.UtcNow.Add(RequiredLevelCheckInterval);
    readonly ControlledLevelSwitch _controlledSwitch;

    public BrowserHttpSink(
        HttpClient httpClient,
        string endpointUrl,
        long? eventBodyLimitBytes,
        ControlledLevelSwitch controlledSwitch,
        bool disposeHttpClient,
        bool enableCompression = true,
        int maxRetries = 2,
        int batchSizeLimit = DefaultBatchPostingLimit,
        TimeSpan? period = null,
        int queueSizeLimit = DefaultQueueSizeLimit)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(controlledSwitch);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);

        _endpointUrl = endpointUrl ?? throw new ArgumentNullException(nameof(endpointUrl));
        _eventBodyLimitBytes = eventBodyLimitBytes;
        _controlledSwitch = controlledSwitch;
        _httpClient = httpClient;
        _disposeHttpClient = disposeHttpClient;
        _enableCompression = enableCompression;
        _maxRetries = maxRetries;
        _batchSizeLimit = batchSizeLimit;

        _channel = Channel.CreateBounded<LogEvent>(new BoundedChannelOptions(queueSizeLimit)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _batchLoop = Task.Run(() => BatchLoopAsync(period ?? DefaultPeriod, _cts.Token));
    }

    /// <summary>
    /// Enqueues a log event for batched delivery.
    /// </summary>
    public void Emit(LogEvent logEvent)
    {
        _channel.Writer.TryWrite(logEvent);
    }

    async Task BatchLoopAsync(TimeSpan period, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(period);

        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await DrainAndSendAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Flush remaining events on shutdown
        }

        // Final flush
        await DrainAndSendAsync(CancellationToken.None).ConfigureAwait(false);
    }

    async Task DrainAndSendAsync(CancellationToken ct)
    {
        try
        {
            var batch = new List<LogEvent>(_batchSizeLimit);

            while (batch.Count < _batchSizeLimit && _channel.Reader.TryRead(out var evt))
            {
                batch.Add(evt);
            }

            if (batch.Count > 0)
            {
                await PostBatchAsync(batch, ct).ConfigureAwait(false);
            }
            else
            {
                // Empty batch — check level control
                if (_controlledSwitch.IsActive &&
                    _nextRequiredLevelCheckUtc < DateTime.UtcNow)
                {
                    await PostBatchAsync(batch, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            SelfLog.WriteLine("Exception in batch loop: {0}", ex);
        }
    }

    /// <summary>
    /// Posts a batch of events to the server, visible for unit testing.
    /// </summary>
    internal async Task PostBatchAsync(IEnumerable<LogEvent> events, CancellationToken ct = default)
    {
        const int BaseDelayMs = 500;

        _nextRequiredLevelCheckUtc = DateTime.UtcNow.Add(RequiredLevelCheckInterval);

        var payload = FormatCompactPayload(events, _eventBodyLimitBytes);
        var requestBody = _enableCompression
            ? CompressPayload(payload)
            : Encoding.UTF8.GetBytes(payload);

        Exception? lastException = null;

        for (var attempt = 0; attempt <= _maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var content = CreateContent(requestBody, _enableCompression);
                using var result = await _httpClient.PostAsync(_endpointUrl, content, ct).ConfigureAwait(false);
                if (!result.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"Received failed result {result.StatusCode} when posting events to the server.");
                }

                var returned = await result.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                _controlledSwitch.Update(SerilogServerApi.ReadEventInputResult(returned));
                return;
            }
            catch (HttpRequestException ex)
            {
                lastException = ex;
                if (attempt < _maxRetries)
                {
                    var delay = TimeSpan.FromMilliseconds(BaseDelayMs * Math.Pow(2, attempt));
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }

        SelfLog.WriteLine("Failed after {0} attempts: {1}", _maxRetries + 1, lastException?.Message);
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(CompactJsonFormatter))]
    static string FormatCompactPayload(IEnumerable<LogEvent> events, long? eventBodyLimitBytes)
    {
        var payload = new StringWriter();

        foreach (var logEvent in events)
        {
            var buffer = new StringWriter();

            try
            {
                CompactJsonFormatter.FormatEvent(logEvent, buffer, JsonValueFormatter);
            }
            catch (Exception ex)
            {
                LogNonFormattableEvent(logEvent, ex);
                continue;
            }

            var json = buffer.ToString();
            if (CheckEventBodySize(json, eventBodyLimitBytes))
            {
                payload.WriteLine(json);
            }
        }

        return payload.ToString();
    }

    static ByteArrayContent CreateContent(byte[] body, bool compressed)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(SerilogServerApi.CompactLogEventFormatMimeType);
        if (compressed)
        {
            content.Headers.ContentEncoding.Add("gzip");
        }

        return content;
    }

    static byte[] CompressPayload(string payload)
    {
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(payloadBytes, 0, payloadBytes.Length);
        }

        return output.ToArray();
    }

    static bool CheckEventBodySize(string json, long? eventBodyLimitBytes)
    {
        if (eventBodyLimitBytes.HasValue &&
            Encoding.UTF8.GetByteCount(json) > eventBodyLimitBytes.Value)
        {
            SelfLog.WriteLine(
                "Event JSON representation exceeds the byte size limit of {0} set for this sink and will be dropped; data: {1}",
                eventBodyLimitBytes, json);
            return false;
        }

        return true;
    }

    static void LogNonFormattableEvent(LogEvent logEvent, Exception ex)
    {
        SelfLog.WriteLine(
            "Event at {0} with message template {1} could not be formatted into JSON for the server and will be dropped: {2}",
            logEvent.Timestamp.ToString("o"), logEvent.MessageTemplate.Text, ex);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _channel.Writer.TryComplete();

        try
        {
            _batchLoop.GetAwaiter().GetResult();
        }
        catch
        {
            // Best-effort flush on dispose
        }

        _cts.Dispose();

        if (_disposeHttpClient)
            _httpClient.Dispose();
    }
}