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
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Formatting.Compact;
using Serilog.Formatting.Json;
using Serilog.Sinks.PeriodicBatching;

namespace Serilog.Sinks.BrowserHttp;

/// <summary>
/// Sends log events to an HTTP endpoint in batches using the CLEF format.
/// Uses <see cref="IBatchedLogEventSink"/> (PeriodicBatching v4.x) which
/// is fully async and WASM-safe — no <c>Monitor</c>, no <c>System.Threading.Timer</c>.
/// </summary>
sealed class BrowserHttpSink : IBatchedLogEventSink, IDisposable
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

    DateTime _nextRequiredLevelCheckUtc = DateTime.UtcNow.Add(RequiredLevelCheckInterval);
    readonly ControlledLevelSwitch _controlledSwitch;

    public BrowserHttpSink(
        HttpClient httpClient,
        string endpointUrl,
        long? eventBodyLimitBytes,
        ControlledLevelSwitch controlledSwitch,
        bool disposeHttpClient,
        bool enableCompression = true,
        int maxRetries = 2)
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
    }

    public async Task EmitBatchAsync(IEnumerable<LogEvent> events)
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
            try
            {
                using var content = CreateContent(requestBody, _enableCompression);
                using var result = await _httpClient.PostAsync(_endpointUrl, content).ConfigureAwait(false);
                if (!result.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"Received failed result {result.StatusCode} when posting events to the server.");
                }

                var returned = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
                _controlledSwitch.Update(SerilogServerApi.ReadEventInputResult(returned));
                return;
            }
            catch (HttpRequestException ex)
            {
                lastException = ex;
                if (attempt < _maxRetries)
                {
                    var delay = TimeSpan.FromMilliseconds(BaseDelayMs * Math.Pow(2, attempt));
                    await Task.Delay(delay).ConfigureAwait(false);
                }
            }
        }

        throw new LoggingFailedException($"Failed after {_maxRetries + 1} attempts: {lastException?.Message}");
    }

    public async Task OnEmptyBatchAsync()
    {
        if (_controlledSwitch.IsActive &&
            _nextRequiredLevelCheckUtc < DateTime.UtcNow)
        {
            await EmitBatchAsync(Array.Empty<LogEvent>());
        }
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
        if (_disposeHttpClient)
            _httpClient.Dispose();
    }
}