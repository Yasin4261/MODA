using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Moda.Checkout;

internal static class ReservationWorkerTelemetry
{
    public const string ActivitySourceName = "Moda.Checkout.Worker";
    private static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    private static readonly Meter Meter = new(ActivitySourceName);
    private static readonly Counter<long> Completed =
        Meter.CreateCounter<long>("moda.checkout.reservation.work.completed");
    private static readonly Histogram<double> Duration =
        Meter.CreateHistogram<double>("moda.checkout.reservation.work.duration", unit: "s");

    public static Activity? Start(PendingReservationWork work)
    {
        var links = ActivityContext.TryParse(work.TraceParent, null, out var parentContext)
            ? new[] { new ActivityLink(parentContext) }
            : Array.Empty<ActivityLink>();

        return ActivitySource.StartActivity(
            "checkout.reservation.process",
            ActivityKind.Consumer,
            parentContext: default,
            tags: null,
            links: links);
    }

    public static void Record(string result, double elapsedSeconds)
    {
        var tag = new KeyValuePair<string, object?>("result", result);
        Completed.Add(1, tag);
        Duration.Record(elapsedSeconds, tag);
    }
}
