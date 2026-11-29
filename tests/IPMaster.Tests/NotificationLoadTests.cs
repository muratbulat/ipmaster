using System.Diagnostics;
using System.Net;
using IPMaster.Core.Configuration;
using IPMaster.Core.Notifications;
using IPMaster.Infrastructure.Notifications;

namespace IPMaster.Tests;

/// <summary>
/// D-122 load checks: event volumes of 100 … 100,000 through the rule engine and the queue. Bounds are generous (they catch
/// unbounded growth or quadratic work, not small slowdowns); the measured figures are printed for TESTING.md.
/// </summary>
public class NotificationLoadTests
{
    private sealed class CountingProvider : INotificationProvider
    {
        public long Sent;

        public NotificationProviderKind Kind => NotificationProviderKind.Webhook;

        public NotificationProviderCapabilities Capabilities => new(Kind, "counting", true, "", false);

        public string? Validate(NotificationProfile profile) => null;

        public Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct)
        {
            Interlocked.Increment(ref Sent);
            return Task.FromResult(NotificationDeliveryResult.Ok());
        }
    }

    private static NotificationEvent Ev(int i) =>
        new(NotificationCatalog.HostDown, NotificationSource.Monitoring, NotificationSeverity.Error, $"10.{i / 65536 % 256}.{i / 256 % 256}.{i % 256}", "down", "host down", DateTimeOffset.UtcNow)
        { Address = new IPAddress([10, (byte)(i / 65536 % 256), (byte)(i / 256 % 256), (byte)(i % 256)]) };

    [Theory]
    [InlineData(100)]
    [InlineData(1_000)]
    [InlineData(10_000)]
    [InlineData(100_000)]
    public async Task Event_volumes_stay_bounded_in_memory_and_time(int events)
    {
        var hook = new NotificationProfile { Name = "hook", Kind = NotificationProviderKind.Webhook };
        var settings = new AppSettings
        {
            Notifications = new NotificationSettings
            {
                Enabled = true, Profiles = [hook], FlapThreshold = 0, QueueCapacity = 1000, MaxConcurrency = 4, HistoryMaxEntries = 5000,
                Rules = [new NotificationRule { Name = "down", EventTypes = [NotificationCatalog.HostDown], MinSeverity = NotificationSeverity.Warning, ProfileIds = [hook.Id], CooldownMinutes = 15, MaxPerHour = 0 }],
            },
        };
        var provider = new CountingProvider();
        var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = () => settings };
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var sw = Stopwatch.StartNew();
        long accepted = 0;
        for (var i = 0; i < events; i++)
        {
            // a producer that respects the bounded queue (Publish itself never waits: a full queue drops and counts)
            while (svc.Status() is var st && st.QueuedEvents + st.PendingDeliveries > 900) await Task.Yield();
            if (svc.Publish(Ev(i))) accepted++;
        }

        var publish = sw.Elapsed;
        while (svc.Status() is { QueuedEvents: > 0 } or { PendingDeliveries: > 0 }) await Task.Delay(5, TestContext.Current.CancellationToken);
        var total = sw.Elapsed;
        var after = GC.GetTotalMemory(forceFullCollection: true);
        var stop = Stopwatch.StartNew();
        await svc.StopAsync();
        var history = svc.History.Items.Count;
        var line = $"{events,7:N0} events: publish {publish.TotalMilliseconds:N0} ms, all processed {total.TotalMilliseconds:N0} ms ({events / Math.Max(0.001, total.TotalSeconds):N0} events/s), "
                   + $"delivered {provider.Sent:N0}, dropped {svc.Status().Dropped:N0}, history {history:N0}, heap +{(after - before) / 1024.0 / 1024.0:N1} MB, stop {stop.ElapsedMilliseconds} ms";
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine("LOAD " + line);

        Assert.True(total < TimeSpan.FromMinutes(2), line);
        Assert.InRange(history, 1, 5000); // bounded by HistoryMaxEntries, whatever the volume
        Assert.True(after - before < 200L * 1024 * 1024, line); // no unbounded growth
        Assert.Equal(events, provider.Sent); // every target is distinct: all delivered, none silently lost under back-pressure
        Assert.Equal(0, svc.Status().Dropped);
    }
}
