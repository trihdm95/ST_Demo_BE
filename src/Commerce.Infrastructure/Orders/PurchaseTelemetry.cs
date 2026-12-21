using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Commerce.Infrastructure.Orders;

public static class PurchaseTelemetry
{
    public const string Name = "Commerce.Purchases";
    internal static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("commerce.purchase.attempts");
    private static readonly Counter<long> Commits = Meter.CreateCounter<long>("commerce.purchase.committed");
    private static readonly Counter<long> Rollbacks = Meter.CreateCounter<long>("commerce.purchase.rollbacks");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("commerce.purchase.duration", "ms");
    private static readonly Counter<long> Admission = Meter.CreateCounter<long>("commerce.purchase.admission");
    private static readonly Histogram<double> AdmissionDuration = Meter.CreateHistogram<double>("commerce.purchase.admission.duration", "ms");
    private static readonly Counter<long> Recovery = Meter.CreateCounter<long>("commerce.purchase.admission.recovery");

    public static void RecordAttempt(string outcome, long started)
    {
        var tag = new KeyValuePair<string, object?>("outcome", outcome);
        Attempts.Add(1, tag);
        Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tag);
        Activity.Current?.SetTag("purchase.outcome", outcome);
    }

    internal static void RecordCommit() => Commits.Add(1);
    internal static void RecordRollback() => Rollbacks.Add(1);

    internal static void RecordAdmission(string outcome, long started)
    {
        var tag = new KeyValuePair<string, object?>("outcome", outcome);
        Admission.Add(1, tag);
        AdmissionDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tag);
    }

    internal static void RecordRecovery(string outcome) =>
        Recovery.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}
