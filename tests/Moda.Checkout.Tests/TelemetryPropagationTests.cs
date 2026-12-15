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
