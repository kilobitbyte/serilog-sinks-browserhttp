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

using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;
using Serilog.Sinks.BrowserHttp;
using Serilog.Sinks.PeriodicBatching;

namespace Serilog;

/// <summary>
/// Extends Serilog configuration to write events via HTTP.
/// </summary>
public static class LoggerConfigurationBrowserHttpExtensions
{
    const string DefaultOriginEndpointUrl = "ingest";

    /// <summary>
    /// Adds a sink that writes log events to an HTTP server.
    /// </summary>
    /// <param name="loggerSinkConfiguration">The logger configuration.</param>
    /// <param name="endpointUrl">The URL of the server logging endpoint.</param>
    /// <param name="restrictedToMinimumLevel">The minimum log event level required 
    /// in order to write an event to the sink.</param>
    /// <param name="batchPostingLimit">The maximum number of events to post in a single batch.</param>
    /// <param name="period">The time to wait between checking for event batches.</param>
    /// <param name="eventBodyLimitBytes">The maximum size, in bytes, that the JSON representation of
    /// an event may take before it is dropped rather than being sent to the server. Specify null for no limit.
    /// The default is 265 KB.</param>
    /// <param name="controlLevelSwitch">If provided, the switch will be updated based on the server''s level setting
    /// for the corresponding API key. Passing the same key to MinimumLevel.ControlledBy() will make the whole pipeline
    /// dynamically controlled. Do not specify <paramref name="restrictedToMinimumLevel"/> with this setting.</param>
    /// <param name="messageHandler">Used to construct the HttpClient that will send the log messages to the ingestion endpoint.</param>
    /// <param name="queueSizeLimit">The maximum number of events that will be held in-memory while waiting to ship them to
    /// the server. Beyond this limit, events will be dropped. The default is 100,000.</param>
    /// <param name="defaultRequestHeaders">Custom HTTP headers to include with every request.</param>
    /// <returns>Logger configuration, allowing configuration to continue.</returns>
    /// <exception cref="ArgumentNullException">A required parameter is null.</exception>
    public static LoggerConfiguration BrowserHttp(
        this LoggerSinkConfiguration loggerSinkConfiguration,
        string endpointUrl = DefaultOriginEndpointUrl,
        LogEventLevel restrictedToMinimumLevel = LevelAlias.Minimum,
        int batchPostingLimit = BrowserHttpSink.DefaultBatchPostingLimit,
        TimeSpan? period = null,
        long? eventBodyLimitBytes = 256 * 1024,
        LoggingLevelSwitch? controlLevelSwitch = null,
        int queueSizeLimit = BrowserHttpSink.DefaultQueueSizeLimit,
        HttpMessageHandler? messageHandler = null,
        IDictionary<string, string>? defaultRequestHeaders = null,
        bool enableCompression = true,
        int maxRetries = 2)
    {
        ArgumentNullException.ThrowIfNull(loggerSinkConfiguration);
        ArgumentNullException.ThrowIfNull(endpointUrl);
        ArgumentOutOfRangeException.ThrowIfNegative(queueSizeLimit);

        var defaultedPeriod = period ?? BrowserHttpSink.DefaultPeriod;
        var httpClient = messageHandler == null ? new HttpClient() : new HttpClient(messageHandler);

        if (defaultRequestHeaders != null)
        {
            foreach (var header in defaultRequestHeaders)
            {
                httpClient.DefaultRequestHeaders.Add(header.Key, header.Value);
            }
        }

        var browserHttpSink = new BrowserHttpSink(
            httpClient,
            endpointUrl,
            eventBodyLimitBytes,
            new ControlledLevelSwitch(controlLevelSwitch),
            disposeHttpClient: true,
            enableCompression: enableCompression,
            maxRetries: maxRetries);

        var batchingOptions = new PeriodicBatchingSinkOptions
        {
            BatchSizeLimit = batchPostingLimit,
            Period = defaultedPeriod,
            QueueLimit = queueSizeLimit
        };

        var sink = new PeriodicBatchingSink(browserHttpSink, batchingOptions);
        return loggerSinkConfiguration.Sink(sink, restrictedToMinimumLevel);
    }

    /// <summary>
    /// Adds a sink that writes log events to an HTTP server using the provided <see cref="HttpClient"/>.
    /// </summary>
    /// <param name="loggerSinkConfiguration">The logger configuration.</param>
    /// <param name="httpClient">The HttpClient that will send the log messages to the ingestion endpoint.</param>
    /// <param name="endpointUrl">The URL of the server logging endpoint.</param>
    /// <param name="restrictedToMinimumLevel">The minimum log event level required 
    /// in order to write an event to the sink.</param>
    /// <param name="batchPostingLimit">The maximum number of events to post in a single batch.</param>
    /// <param name="period">The time to wait between checking for event batches.</param>
    /// <param name="eventBodyLimitBytes">The maximum size, in bytes, that the JSON representation of
    /// an event may take before it is dropped rather than being sent to the server. Specify null for no limit.
    /// The default is 265 KB.</param>
    /// <param name="controlLevelSwitch">If provided, the switch will be updated based on the server''s level setting
    /// for the corresponding API key.</param>
    /// <param name="queueSizeLimit">The maximum number of events that will be held in-memory while waiting to ship them to
    /// the server. Beyond this limit, events will be dropped. The default is 100,000.</param>
    /// <returns>Logger configuration, allowing configuration to continue.</returns>
    /// <exception cref="ArgumentNullException">A required parameter is null.</exception>
    public static LoggerConfiguration BrowserHttp(
        this LoggerSinkConfiguration loggerSinkConfiguration,
        HttpClient httpClient,
        string endpointUrl = DefaultOriginEndpointUrl,
        LogEventLevel restrictedToMinimumLevel = LevelAlias.Minimum,
        int batchPostingLimit = BrowserHttpSink.DefaultBatchPostingLimit,
        TimeSpan? period = null,
        long? eventBodyLimitBytes = 256 * 1024,
        LoggingLevelSwitch? controlLevelSwitch = null,
        int queueSizeLimit = BrowserHttpSink.DefaultQueueSizeLimit,
        bool enableCompression = true,
        int maxRetries = 2)
    {
        ArgumentNullException.ThrowIfNull(loggerSinkConfiguration);
        ArgumentNullException.ThrowIfNull(endpointUrl);
        ArgumentOutOfRangeException.ThrowIfNegative(queueSizeLimit);

        var defaultedPeriod = period ?? BrowserHttpSink.DefaultPeriod;

        var browserHttpSink = new BrowserHttpSink(
            httpClient,
            endpointUrl,
            eventBodyLimitBytes,
            new ControlledLevelSwitch(controlLevelSwitch),
            disposeHttpClient: false,
            enableCompression: enableCompression,
            maxRetries: maxRetries);

        var batchingOptions = new PeriodicBatchingSinkOptions
        {
            BatchSizeLimit = batchPostingLimit,
            Period = defaultedPeriod,
            QueueLimit = queueSizeLimit
        };

        var sink = new PeriodicBatchingSink(browserHttpSink, batchingOptions);
        return loggerSinkConfiguration.Sink(sink, restrictedToMinimumLevel);
    }
}
