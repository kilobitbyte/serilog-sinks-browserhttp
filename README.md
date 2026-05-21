# Serilog.Sinks.BrowserHttp

[![NuGet: Serilog.Sinks.BrowserHttp](https://img.shields.io/nuget/v/Serilog.Sinks.BrowserHttp.svg)](https://www.nuget.org/packages/Serilog.Sinks.BrowserHttp)
[![NuGet: Serilog.AspNetCore.Ingestion](https://img.shields.io/nuget/v/Serilog.AspNetCore.Ingestion.svg)](https://www.nuget.org/packages/Serilog.AspNetCore.Ingestion)
[![Build status](https://ci.appveyor.com/api/projects/status/3cdhiwgd59sfdpg5?svg=true)](https://ci.appveyor.com/project/NicholasBlumhardt/serilog-sinks-browserhttp)

A Serilog sink for Blazor WebAssembly that batches browser-side log events and posts them to an HTTP endpoint in CLEF (Compact Log Event Format). This repository also ships a companion ASP.NET Core ingestion package that accepts those CLEF batches and forwards them into server-side Serilog pipelines.

## Packages

- `Serilog.Sinks.BrowserHttp` — client-side WASM sink targeting `net8.0;net10.0`
- `Serilog.AspNetCore.Ingestion` — ASP.NET Core middleware targeting `net8.0;net10.0`

## Installation

### Blazor WebAssembly client

```powershell
dotnet add package Serilog.Sinks.BrowserHttp
```

### ASP.NET Core server ingestion

```powershell
dotnet add package Serilog.AspNetCore.Ingestion
```

## Quick start: Blazor WebAssembly client

```csharp
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.JSInterop;
using Serilog;
using Serilog.Core;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
var levelSwitch = new LoggingLevelSwitch();
var ingestUrl = $"{builder.HostEnvironment.BaseAddress}ingest";

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.ControlledBy(levelSwitch)
    .WriteTo.BrowserConsole()
    .WriteTo.BrowserHttp(
        ingestUrl,
        controlLevelSwitch: levelSwitch,
        enableCompression: true,
        maxRetries: 2)
    .CreateLogger();

var host = builder.Build();
await BeaconInterop.InitializeAsync(
    host.Services.GetRequiredService<IJSRuntime>(),
    ingestUrl);

await host.RunAsync();
```

What this gives you:

- batched CLEF payloads over the browser HTTP stack
- gzip compression enabled by default
- exponential backoff retries for transient failures
- optional `navigator.sendBeacon()` support during page unload

## Quick start: ASP.NET Core server ingestion

```csharp
using Serilog;
using Serilog.Core;

var builder = WebApplication.CreateBuilder(args);
var clientLevelSwitch = new LoggingLevelSwitch();

builder.Host.UseSerilog((context, services, configuration) => configuration
    .MinimumLevel.Information()
    .WriteTo.Console());

var app = builder.Build();

app.UseSerilogIngestion(options =>
{
    options.EndpointPath = "/ingest";
    options.ClientLevelSwitch = clientLevelSwitch;
    options.AllowedSourceContexts = ["MyApp", "MyApp.Client"];
    options.BlockedSourceContexts = ["MyApp.Client.Noisy"];
});

app.MapGet("/", () => "OK");
app.Run();
```

The ingestion middleware accepts plain or gzip-compressed newline-delimited CLEF, parses events with `System.Text.Json`, applies optional `SourceContext` filtering, and writes accepted events into the configured Serilog pipeline.

## Configuration options

### `WriteTo.BrowserHttp()`

| Option | Default | Description |
| --- | --- | --- |
| `endpointUrl` | `"ingest"` | Target ingestion endpoint. Relative URLs work well for same-origin server relay. |
| `restrictedToMinimumLevel` | `LevelAlias.Minimum` | Per-sink minimum level. |
| `batchPostingLimit` | `1000` | Maximum events per batch. |
| `period` | `00:00:02` | Flush interval for queued events. |
| `eventBodyLimitBytes` | `262144` | Per-event CLEF size limit before dropping an event. |
| `controlLevelSwitch` | `null` | Lets the server control client log level. |
| `queueSizeLimit` | `100000` | Maximum queued events before new events are dropped. |
| `messageHandler` | `null` | Optional custom `HttpMessageHandler` for client construction. |
| `defaultRequestHeaders` | `null` | Extra headers included on each request. |
| `enableCompression` | `true` | Compresses payloads with gzip and sends `Content-Encoding: gzip`. |
| `maxRetries` | `2` | Retry count for failed HTTP posts using exponential backoff. |

### `UseSerilogIngestion()` / `SerilogIngestionOptions`

| Option | Default | Description |
| --- | --- | --- |
| `EndpointPath` | `"/ingest"` | Middleware path that accepts client log batches. |
| `OriginPropertyName` | `"Origin"` | Optional property added to distinguish client-originated events. |
| `Logger` | `Log.Logger` | Target logger used to emit ingested events. |
| `EventBodyLimitBytes` | `null` | Optional maximum line length before the middleware drops an event. |
| `ClientLevelSwitch` | `null` | Returns server-controlled minimum level metadata to clients. |
| `AllowedSourceContexts` | `null` | Optional allow-list of `SourceContext` prefixes. |
| `BlockedSourceContexts` | `null` | Optional deny-list of `SourceContext` prefixes applied after allow-list checks. |

## New features in v2.x

### Gzip compression

Client batches are gzip-compressed by default. The sink now uses `ByteArrayContent`, sets `Content-Type: application/vnd.serilog.clef`, and adds `Content-Encoding: gzip` when compression is enabled.

### `navigator.sendBeacon()` helper

`BeaconInterop` gives Blazor WebAssembly apps a small JS interop helper for wiring `beforeunload` and flushing queued CLEF lines with `navigator.sendBeacon()`.

### Exponential backoff retries

Transient request failures are retried with exponential backoff. The default behavior is 3 total attempts (`maxRetries = 2`).

### Source context filtering

Server ingestion can now allow or block events by `SourceContext` prefix so noisy client subsystems can be filtered before they hit server-side sinks.

### System.Text.Json ingestion

The ASP.NET Core ingestion package now parses CLEF with a native `System.Text.Json` parser instead of `Serilog.Formatting.Compact.Reader`, removing the Newtonsoft.Json dependency from the ingestion path.

## Migration guide: v1.x to v2.x

### What changed

- Target frameworks are now `net8.0;net10.0`
- client payload compression is enabled by default
- client delivery now retries transient HTTP failures
- ingestion uses a new `System.Text.Json` CLEF parser
- ingestion no longer depends on `Serilog.Formatting.Compact.Reader` / Newtonsoft.Json
- optional allow/block `SourceContext` filtering is available on the server
- `BeaconInterop` is available for unload-time flushing scenarios

### Upgrade steps

1. Update both NuGet packages to the latest v2.x versions.
2. If you have infrastructure inspecting request bodies, account for gzip compression or disable it with `enableCompression: false`.
3. If you used custom server filtering previously, consider moving that logic into `AllowedSourceContexts` / `BlockedSourceContexts`.
4. If you relied on Newtonsoft.Json being transitively available from ingestion, reference it directly in your application instead.
5. If unload flushing matters, call `BeaconInterop.InitializeAsync()` during Blazor WASM startup.

### Compatibility notes

- Existing `WriteTo.BrowserHttp()` calls continue to work because new parameters are optional.
- If your ingestion endpoint is not this package, confirm it accepts `Content-Encoding: gzip`.
- The server middleware now accepts gzip automatically, so the two packages remain compatible out of the box.

## .NET 10 WebAssembly compatibility notes

- Both packages target `net10.0` alongside `net8.0`.
- The client library is marked `IsTrimmable` and `IsAotCompatible` for modern WebAssembly publish pipelines.
- The ingestion package is also marked `IsTrimmable` and `IsAotCompatible`.
- The server-side parser avoids the Newtonsoft.Json dependency chain that can complicate trim/AOT analysis.
- For best results on WebAssembly publish, keep linker warnings visible and test any custom enrichers/formatters in trimmed builds.

## Sample applications

See `samples\Client` and `samples\Server` for an end-to-end demo that wires the Browser HTTP sink to the ASP.NET Core ingestion middleware.
