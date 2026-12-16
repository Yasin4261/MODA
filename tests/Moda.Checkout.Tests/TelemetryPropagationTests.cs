using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using Xunit;

namespace Moda.Checkout.Tests;

public sealed class TelemetryPropagationTests
{
    [Fact]
    public void Unsampled_outbound_context_only_injects_traceparent()
    {
        const string traceStateSentinel = "unsampled-tracestate-sentinel";
        var activityContext = new ActivityContext(
            ActivityTraceId.CreateRandom(),
            ActivitySpanId.CreateRandom(),
            ActivityTraceFlags.None,
            traceState: $"vendor={traceStateSentinel}",
            isRemote: true);
        var carrier = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var propagator = new global::TraceParentOnlyPropagator();

        propagator.Inject(new PropagationContext(activityContext, Baggage.Current), carrier,
            (headers, name, value) => headers[name] = value);

        Assert.True(carrier.TryGetValue("traceparent", out var traceParent));
        Assert.True(traceParent!.EndsWith("-00", StringComparison.Ordinal));
        Assert.False(carrier.ContainsKey("tracestate"));
        Assert.Single(carrier);
        Assert.DoesNotContain(traceStateSentinel, string.Join("\n", carrier.Values));
    }

    [Fact]
    public void Inbound_context_discards_tracestate_even_when_unsampled()
    {
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();
        var carrier = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["traceparent"] = $"00-{traceId}-{spanId}-00",
            ["tracestate"] = "vendor=untrusted-state-sentinel",
        };
        var extracted = new global::TraceParentOnlyPropagator().Extract(
            default,
            carrier,
            (headers, name) => headers.TryGetValue(name, out var value)
                ? new[] { value }
                : Array.Empty<string>());

        Assert.Equal(traceId, extracted.ActivityContext.TraceId);
        Assert.Equal(ActivityTraceFlags.None, extracted.ActivityContext.TraceFlags);
        Assert.Null(extracted.ActivityContext.TraceState);
    }
}

[CollectionDefinition("Runtime propagation", DisableParallelization = true)]
public sealed class RuntimePropagationCollection { }

[Collection("Runtime propagation")]
public sealed class RuntimePropagationTests
{
    [Fact]
    public void Runtime_extraction_discards_baggage_and_tracestate()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["traceparent"] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-00",
            ["tracestate"] = "vendor=private-state",
            ["baggage"] = "secret=private-baggage",
        };
        static void GetHeader(object? carrier, string field, out string? value, out IEnumerable<string>? values)
        {
            values = null;
            value = ((Dictionary<string, string>)carrier!).GetValueOrDefault(field);
        }

        var propagator = new global::TraceParentOnlyDistributedContextPropagator();
        propagator.ExtractTraceIdAndState(headers, GetHeader, out var traceParent, out var traceState);
        Assert.Equal(headers["traceparent"], traceParent);
        Assert.Null(traceState);
        Assert.Null(propagator.ExtractBaggage(headers, GetHeader));
    }

    [Fact]
    public async Task HttpClient_runtime_propagation_sends_only_traceparent()
    {
        var previous = DistributedContextPropagator.Current;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            DistributedContextPropagator.Current = new global::TraceParentOnlyDistributedContextPropagator();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            async Task<string> ReceiveAsync()
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, false, 1024, leaveOpen: true);
                var lines = new List<string>();
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
                    lines.Add(line);
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), timeout.Token);
                return string.Join("\n", lines);
            }

            var received = ReceiveAsync();
            using var activity = new Activity("loopback").SetIdFormat(ActivityIdFormat.W3C).Start();
            activity.TraceStateString = "vendor=private-state";
            activity.AddBaggage("secret", "private-baggage");
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var response = await http.GetAsync($"http://127.0.0.1:{port}/", timeout.Token);
            response.EnsureSuccessStatusCode();
            var request = await received;
            Assert.Contains("traceparent:", request, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("tracestate:", request, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("baggage:", request, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private-state", request);
            Assert.DoesNotContain("private-baggage", request);
        }
        finally
        {
            DistributedContextPropagator.Current = previous;
            listener.Stop();
        }
    }
}
