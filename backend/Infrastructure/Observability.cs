using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

internal static class ModaTelemetry
{
    private const string OtlpEndpointSetting = "OTEL_EXPORTER_OTLP_ENDPOINT";

    public static void Configure(WebApplicationBuilder builder, string serviceName, bool includeCheckoutWorker = false)
    {
        Activity.DefaultIdFormat = ActivityIdFormat.W3C;
        Activity.ForceDefaultIdFormat = true;
        Sdk.SetDefaultTextMapPropagator(new TraceParentOnlyPropagator());
        var runtimePropagator = new TraceParentOnlyDistributedContextPropagator();
        DistributedContextPropagator.Current = runtimePropagator;
        builder.Services.AddSingleton<DistributedContextPropagator>(runtimePropagator);

        var traceRatio = ReadTraceRatio(builder.Configuration["MODA_TELEMETRY_TRACE_RATIO"]);
        var endpoint = builder.Configuration[OtlpEndpointSetting];
        if (!string.IsNullOrWhiteSpace(endpoint) &&
            (!Uri.TryCreate(endpoint, UriKind.Absolute, out var parsedEndpoint) ||
             (parsedEndpoint.Scheme != Uri.UriSchemeHttp &&
              parsedEndpoint.Scheme != Uri.UriSchemeHttps) ||
             !string.IsNullOrEmpty(parsedEndpoint.UserInfo)))
        {
            throw new InvalidOperationException(
                "OTEL_EXPORTER_OTLP_ENDPOINT must be an absolute HTTP(S) URL without embedded credentials.");
        }

        var exportEnabled = !string.IsNullOrWhiteSpace(endpoint);
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource =>
            {
                // Avoid arbitrary environment resource attributes and keep service identity fixed.
                resource.Clear().AddService(serviceName).AddTelemetrySdk();
            })
            .WithTracing(tracing =>
            {
                tracing
                    .SetSampler(new TraceIdRatioBasedSampler(traceRatio))
                    .AddAspNetCoreInstrumentation(options =>
                    {
                        options.RecordException = false;
                        options.EnrichWithException = null;
                    })
                    .AddHttpClientInstrumentation(options =>
                    {
                        options.RecordException = false;
                        options.EnrichWithException = null;
                    })
                    .AddProcessor(new PrivacyActivityProcessor());

                if (includeCheckoutWorker)
                    tracing.AddSource("Moda.Checkout.Worker");
                if (exportEnabled)
                    tracing.AddOtlpExporter();
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter("Microsoft.AspNetCore.Hosting")
                    .AddView("http.server.request.duration", new MetricStreamConfiguration
                    {
                        TagKeys = new[] { "http.request.method", "http.response.status_code" },
                    })
                    .AddView("http.server.active_requests", new MetricStreamConfiguration
                    {
                        TagKeys = new[] { "http.request.method" },
                    });

                if (includeCheckoutWorker)
                {
                    metrics
                        .AddMeter("Moda.Checkout.Worker")
                        .AddView("moda.checkout.reservation.work.count", new MetricStreamConfiguration
                        {
                            TagKeys = new[] { "result" },
                        })
                        .AddView("moda.checkout.reservation.work.duration", new MetricStreamConfiguration
                        {
                            TagKeys = new[] { "result" },
                        });
                }

                if (exportEnabled)
                    metrics.AddOtlpExporter();
            });
    }

    private static double ReadTraceRatio(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return 0.05;

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio) ||
            !double.IsFinite(ratio) || ratio is < 0 or > 1)
        {
            throw new InvalidOperationException(
                "MODA_TELEMETRY_TRACE_RATIO must be a finite number between 0 and 1.");
        }

        return ratio;
    }
}

internal sealed class PrivacyActivityProcessor : BaseProcessor<Activity>
{
    private static readonly string[] AllowedMethods =
    {
        "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS",
    };

    public override void OnStart(Activity activity)
    {
        // TraceState may contain vendor-specific values. Do not export or propagate it.
        activity.TraceStateString = null;
    }

    public override void OnEnd(Activity activity)
    {
        activity.TraceStateString = null;
        var methodValue = activity.GetTagItem("http.request.method") ??
                          activity.GetTagItem("http.method");
        var method = NormalizeMethod(methodValue as string);
        var status = ReadStatusCode(activity.GetTagItem("http.response.status_code") ??
                                    activity.GetTagItem("http.status_code"));

        foreach (var tag in activity.TagObjects.Select(tag => tag.Key).ToArray())
            activity.SetTag(tag, null);

        activity.DisplayName = activity.Kind switch
        {
            ActivityKind.Server => "HTTP server request",
            ActivityKind.Client => "HTTP client request",
            ActivityKind.Consumer => "Background work",
            _ => "Service operation",
        };

        activity.SetStatus(activity.Status);
        if (method is not null)
            activity.SetTag("http.request.method", method);
        if (status is not null)
            activity.SetTag("http.response.status_code", status.Value);
    }

    private static string? NormalizeMethod(string? method)
    {
        if (string.IsNullOrWhiteSpace(method))
            return null;

        var normalized = method.ToUpperInvariant();
        return AllowedMethods.Contains(normalized, StringComparer.Ordinal) ? normalized : "OTHER";
    }

    private static int? ReadStatusCode(object? value) => value switch
    {
        int code when code is >= 100 and <= 599 => code,
        long code when code is >= 100 and <= 599 => (int)code,
        _ => null,
    };
}

public sealed class TraceParentOnlyPropagator : TextMapPropagator
{
    private static readonly TraceContextPropagator Inner = new();
    private static readonly ISet<string> PropagationFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "traceparent",
    };

    public override ISet<string> Fields => PropagationFields;

    public override PropagationContext Extract<T>(
        PropagationContext context,
        T carrier,
        Func<T, string, IEnumerable<string>?> getter)
    {
        var extracted = Inner.Extract(context, carrier, (currentCarrier, field) =>
            string.Equals(field, "tracestate", StringComparison.OrdinalIgnoreCase)
                ? Array.Empty<string>()
                : getter(currentCarrier, field));

        return new PropagationContext(WithoutTraceState(extracted.ActivityContext), extracted.Baggage);
    }

    public override void Inject<T>(
        PropagationContext context,
        T carrier,
        Action<T, string, string> setter)
    {
        var activityContext = WithoutTraceState(context.ActivityContext);
        Inner.Inject(new PropagationContext(activityContext, context.Baggage), carrier,
            (currentCarrier, field, value) =>
            {
                if (string.Equals(field, "traceparent", StringComparison.OrdinalIgnoreCase))
                    setter(currentCarrier, field, value);
            });
    }

    private static ActivityContext WithoutTraceState(ActivityContext context) =>
        new(context.TraceId, context.SpanId, context.TraceFlags, traceState: null, context.IsRemote);
}

public sealed class TraceParentOnlyDistributedContextPropagator : DistributedContextPropagator
{
    private static readonly DistributedContextPropagator Inner = CreateDefaultPropagator();
    private static readonly IReadOnlyCollection<string> PropagationFields = Array.AsReadOnly(new[] { "traceparent" });

    public override IReadOnlyCollection<string> Fields => PropagationFields;

    public override void Inject(Activity? activity, object? carrier, PropagatorSetterCallback? setter)
    {
        if (setter is null) return;
        Inner.Inject(activity, carrier, (target, field, value) =>
        {
            if (string.Equals(field, "traceparent", StringComparison.OrdinalIgnoreCase))
                setter(target, field, value);
        });
    }

    public override void ExtractTraceIdAndState(
        object? carrier, PropagatorGetterCallback? getter, out string? traceId, out string? traceState)
    {
        Inner.ExtractTraceIdAndState(carrier, getter, out traceId, out _);
        traceState = null;
    }

    public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(
        object? carrier, PropagatorGetterCallback? getter) => null;
}
