using System.Globalization;
using System.Text;
using System.Text.Json;
using IPMaster.Core.Configuration;
using IPMaster.Core.Notifications;
using IPMaster.Infrastructure.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace IPMaster.Cli;

/// <summary>
/// /notify commands (D-122): status, providers, profiles, history, queue, test and send. They use the same settings file and
/// notification engine as the desktop app. No secret is ever read from or printed to the command line: profiles refer to
/// Credential Manager entries by id.
/// </summary>
public sealed partial class CliApp
{
    private NotificationService Notifications => _services.GetRequiredService<NotificationService>();

    private async Task<int> NotifyAsync(CommandLineOptions o, CancellationToken ct)
    {
        var (settings, exit) = await LoadSettingsAsync(o);
        if (settings is null) return exit;
        var svc = Notifications;
        svc.Settings = () => settings;
        var n = settings.Notifications;
        try
        {
            if (o.NotifyTest is not null || o.NotifySend is not null)
            {
                var name = o.NotifyTest ?? o.NotifySend!;
                if (n.Profile(name) is not { } profile)
                {
                    await _err.WriteLineAsync($"error: no notification profile named '{name}'. Profiles: {string.Join(", ", n.Profiles.Select(p => p.Name).DefaultIfEmpty("(none)"))}.");
                    return ExitCodes.Settings;
                }

                if (svc.Provider(profile.Kind)?.Validate(profile) is { } problem)
                {
                    await _err.WriteLineAsync($"error: profile '{profile.Name}': {problem}");
                    return ExitCodes.Settings;
                }

                if (o.NotifySend is not null && (string.IsNullOrWhiteSpace(o.Title) || string.IsNullOrWhiteSpace(o.Message)))
                {
                    await _err.WriteLineAsync("error: /notifysend needs /title:\"...\" and /message:\"...\".");
                    return ExitCodes.Usage;
                }

                var result = o.NotifyTest is not null
                    ? await svc.SendTestAsync(profile, ct)
                    : await svc.SendAsync(profile, o.Title!, o.Message!, ct);
                await WriteResultAsync(o, profile, result);
                return result.Success ? ExitCodes.Ok : ExitCodes.NotifyFailed;
            }

            switch (o.Notify)
            {
                case "providers":
                    await WriteAsync(o, w =>
                    {
                        w.WriteStartArray("providers");
                        foreach (var p in svc.Providers)
                        {
                            w.WriteStartObject();
                            w.WriteString("kind", p.Kind.ToString());
                            w.WriteString("name", p.Name);
                            w.WriteString("status", p.Available ? "available" : "unavailable");
                            w.WriteString("reason", p.Reason);
                            w.WriteEndObject();
                        }

                        foreach (var name in PlannedNotificationProviders.Names)
                        {
                            w.WriteStartObject();
                            w.WriteString("name", name);
                            w.WriteString("status", "planned");
                            w.WriteString("reason", "Not in this build.");
                            w.WriteEndObject();
                        }

                        w.WriteEndArray();
                    }, () => string.Join('\n', svc.Providers.Select(p => $"{p.Name,-24} {(p.Available ? "available" : "unavailable: " + p.Reason)}")
                        .Concat(PlannedNotificationProviders.Names.Select(x => $"{x,-24} planned (not in this build)"))));
                    return ExitCodes.Ok;
                case "profiles":
                    await WriteAsync(o, w =>
                    {
                        w.WriteStartArray("profiles");
                        foreach (var p in n.Profiles)
                        {
                            w.WriteStartObject();
                            w.WriteString("name", p.Name);
                            w.WriteString("provider", p.Kind.ToString());
                            w.WriteBoolean("enabled", p.Enabled);
                            w.WriteString("endpoint", Endpoint(p));
                            w.WriteString("auth", p.Auth.ToString());
                            w.WriteString("problem", svc.Provider(p.Kind)?.Validate(p) ?? "");
                            w.WriteEndObject();
                        }

                        w.WriteEndArray();
                    }, () => n.Profiles.Count == 0
                        ? "No notification profiles. Add them in the desktop app: Options → Notification Center."
                        : string.Join('\n', n.Profiles.Select(p => $"{p.Name,-24} {p.Kind,-8} {(p.Enabled ? "on " : "off")} {Endpoint(p)}  auth {p.Auth}{(svc.Provider(p.Kind)?.Validate(p) is { } bad ? "  problem: " + bad : "")}")));
                    return ExitCodes.Ok;
                case "history":
                case "failed":
                    var items = svc.History.Items.Where(r => o.Notify != "failed" || r.Status == NotificationStatus.Failed).Reverse().Take(o.Json ? 1000 : 50).ToList();
                    await WriteAsync(o, w =>
                    {
                        w.WriteStartArray("history");
                        foreach (var r in items)
                        {
                            w.WriteStartObject();
                            w.WriteString("at", r.At.ToString("O", CultureInfo.InvariantCulture));
                            w.WriteString("source", r.Source.ToString());
                            w.WriteString("type", r.Type);
                            w.WriteString("target", r.Target);
                            w.WriteString("severity", r.Severity.ToString());
                            w.WriteString("profile", r.Profile);
                            w.WriteString("status", r.Status.ToString());
                            w.WriteNumber("attempts", r.Attempts);
                            w.WriteNumber("durationMs", r.DurationMs);
                            w.WriteString("detail", r.Detail);
                            w.WriteEndObject();
                        }

                        w.WriteEndArray();
                    }, () => items.Count == 0 ? "No entries." : string.Join('\n', items.Select(r =>
                        $"{r.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {r.Status,-10} {r.Type,-16} {r.Target,-18} {r.Profile,-18} {r.Attempts}x {r.DurationMs} ms  {r.Detail}")));
                    return ExitCodes.Ok;
                default: // status, queue
                    var st = svc.Status();
                    await WriteAsync(o, w =>
                    {
                        w.WriteBoolean("enabled", n.Enabled);
                        w.WriteBoolean("paused", n.Paused);
                        w.WriteNumber("profiles", n.Profiles.Count(p => p.Enabled));
                        w.WriteNumber("rules", n.Rules.Count(r => r.Enabled));
                        w.WriteNumber("queuedEvents", st.QueuedEvents);
                        w.WriteNumber("pendingDeliveries", st.PendingDeliveries);
                        w.WriteNumber("queueCapacity", Math.Clamp(n.QueueCapacity, 10, 100_000));
                        var all = svc.History.Items;
                        w.WriteNumber("delivered", all.Count(r => r.Status == NotificationStatus.Delivered));
                        w.WriteNumber("failed", all.Count(r => r.Status == NotificationStatus.Failed));
                        w.WriteNumber("suppressed", all.Count(r => r.Status == NotificationStatus.Suppressed));
                        w.WriteNumber("dropped", all.Count(r => r.Status == NotificationStatus.Dropped));
                        if (all.LastOrDefault(r => r.Status == NotificationStatus.Delivered) is { } last) w.WriteString("lastDelivery", last.At.ToString("O", CultureInfo.InvariantCulture));
                    }, () =>
                    {
                        var all = svc.History.Items;
                        return string.Join('\n',
                            $"Notifications: {(n.Enabled ? n.Paused ? "on, paused" : "on" : "off (nothing is sent until enabled in Options → Notification Center)")}",
                            $"Profiles: {n.Profiles.Count(p => p.Enabled)} enabled of {n.Profiles.Count}; rules: {n.Rules.Count(r => r.Enabled)} enabled of {n.Rules.Count}",
                            $"Queue (this process): {st.QueuedEvents} event(s), {st.PendingDeliveries} delivery(ies) pending, capacity {Math.Clamp(n.QueueCapacity, 10, 100_000)}",
                            $"History ({all.Count} entries): {all.Count(r => r.Status == NotificationStatus.Delivered)} delivered, {all.Count(r => r.Status == NotificationStatus.Failed)} failed, " +
                            $"{all.Count(r => r.Status == NotificationStatus.Suppressed)} suppressed, {all.Count(r => r.Status == NotificationStatus.Dropped)} dropped",
                            $"Last delivery: {(all.LastOrDefault(r => r.Status == NotificationStatus.Delivered) is { } l ? l.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture) : "never")}");
                    });
                    return ExitCodes.Ok;
            }
        }
        finally
        {
            await svc.StopAsync();
        }
    }

    private static string Endpoint(NotificationProfile p) => NotificationEndpoints.Display(p); // no URL path, query or full topic (F-5)


    private async Task WriteResultAsync(CommandLineOptions o, NotificationProfile profile, NotificationDeliveryResult r) =>
        await WriteAsync(o, w =>
        {
            w.WriteString("profile", profile.Name);
            w.WriteBoolean("delivered", r.Success);
            if (r.Status is { } s) w.WriteNumber("httpStatus", s);
            w.WriteString("message", r.Message);
        }, () => (r.Success ? $"Delivered to '{profile.Name}': " : $"Not delivered to '{profile.Name}': ") + r.Message, error: !r.Success);

    private async Task WriteAsync(CommandLineOptions o, Action<Utf8JsonWriter> json, Func<string> text, bool error = false)
    {
        if (!o.Json)
        {
            await (error ? _err : _out).WriteLineAsync(text());
            return;
        }

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            json(w);
            w.WriteEndObject();
        }

        await _out.WriteLineAsync(Encoding.UTF8.GetString(ms.ToArray()));
    }

    /// <summary>/auto: publishes the scan event to the rules and, with /notifyprofile, sends the summary to that profile; then drains.</summary>
    private async Task NotifyScanAsync(CommandLineOptions o, AppSettings settings, Core.Scanning.ScanSummary summary, string targets, CancellationToken ct)
    {
        var svc = Notifications;
        svc.Settings = () => settings;
        if (ScanNotifications.From(summary, targets) is { } e)
        {
            svc.Publish(e);
            if (o.NotifyProfile is not null)
            {
                if (settings.Notifications.Profile(o.NotifyProfile) is { } profile)
                {
                    // at most 2 attempts here: an endpoint answering 503 with a long Retry-After must not hold /auto (review of D-122)
                    var r = await svc.SendAsync(profile, e.Title, e.Message, ct, maxAttempts: Math.Min(2, Math.Max(1, profile.MaxAttempts)));
                    if (!o.Quiet || !r.Success) await _err.WriteLineAsync((r.Success ? "Notified " : "warning: not notified ") + $"'{profile.Name}': {r.Message}");
                }
                else
                {
                    await _err.WriteLineAsync($"warning: /notifyprofile: no profile named '{o.NotifyProfile}'.");
                }
            }
        }

        await svc.StopAsync(); // queued rule deliveries get the drain time before the process exits
    }
}
