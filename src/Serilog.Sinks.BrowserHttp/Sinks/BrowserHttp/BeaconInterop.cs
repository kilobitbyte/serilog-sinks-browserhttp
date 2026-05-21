using System.Diagnostics.CodeAnalysis;
using System.Text.Encodings.Web;
using Microsoft.JSInterop;

namespace Serilog.Sinks.BrowserHttp;

/// <summary>
/// Provides JS interop for navigator.sendBeacon() to flush log events on page unload.
/// Call <see cref="InitializeAsync"/> during startup to register the beforeunload handler.
/// </summary>
public static class BeaconInterop
{
    private static IJSRuntime? _jsRuntime;
    private static string? _endpointUrl;
    private static readonly object Lock = new();

    /// <summary>
    /// Initializes the beacon interop with the JS runtime and endpoint URL.
    /// Should be called once during Blazor WASM app startup.
    /// </summary>
    public static async Task InitializeAsync(IJSRuntime jsRuntime, string endpointUrl)
    {
        ArgumentNullException.ThrowIfNull(jsRuntime);
        ArgumentNullException.ThrowIfNull(endpointUrl);

        lock (Lock)
        {
            _jsRuntime = jsRuntime;
            _endpointUrl = endpointUrl;
        }

        var serializedEndpoint = ToJavaScriptStringLiteral(endpointUrl);
        await jsRuntime.InvokeVoidAsync("eval", $$"""
            window.__serilogBeaconQueue = [];
            window.__serilogBeaconEndpoint = {{serializedEndpoint}};
            window.addEventListener('beforeunload', function() {
                if (window.__serilogBeaconQueue.length > 0) {
                    var payload = window.__serilogBeaconQueue.join('\n');
                    navigator.sendBeacon(window.__serilogBeaconEndpoint,
                        new Blob([payload], { type: 'application/vnd.serilog.clef' }));
                    window.__serilogBeaconQueue = [];
                }
            });
            """);
    }

    /// <summary>
    /// Enqueues a CLEF-formatted log line to be sent via sendBeacon on page unload.
    /// </summary>
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(BeaconInterop))]
    public static async Task EnqueueAsync(string clefLine)
    {
        if (_jsRuntime == null || _endpointUrl == null)
        {
            return;
        }

        try
        {
            await _jsRuntime.InvokeVoidAsync(
                "eval",
                "window.__serilogBeaconQueue && window.__serilogBeaconQueue.push(" +
                ToJavaScriptStringLiteral(clefLine) + ")");
        }
        catch
        {
            // Best-effort; don't throw from logging infrastructure.
        }
    }

    static string ToJavaScriptStringLiteral(string value)
    {
        return $"\"{JavaScriptEncoder.Default.Encode(value)}\"";
    }
}
