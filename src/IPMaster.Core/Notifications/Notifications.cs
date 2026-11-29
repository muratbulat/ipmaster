using System.Net;

namespace IPMaster.Core.Notifications;

/// <summary>Severity of a notification event (D-122). Providers map it to their own priority scale.</summary>
public enum NotificationSeverity
{
    Trace,
    Information,
    Success,
    Warning,
    Error,
    Critical,
}

/// <summary>Where an event comes from. Only modules that really publish events are listed (D-122).</summary>
public enum NotificationSource
{
    BackgroundScan,
    Monitoring,
    Scan,
    Test,
}

/// <summary>One kind of event in the catalog: id, source, label, default severity, and the problem event it resolves (recovery).</summary>
public sealed record NotificationEventKind(string Id, NotificationSource Source, string Label, NotificationSeverity DefaultSeverity, string? Resolves = null)
{
    /// <summary>A problem: opens an alert that a recovery event (<see cref="Resolves"/> = this id) closes.</summary>
    public bool IsProblem => NotificationCatalog.All.Any(k => k.Resolves == Id);
}

/// <summary>The events IPMaster publishes today (D-122). A type that is not here is never offered in rules.</summary>
public static class NotificationCatalog
{
    public const string DeviceJoined = "device.joined";
    public const string DeviceLeft = "device.left";
    public const string NewMac = "device.newmac";
    public const string IpChanged = "device.ipchanged";
    public const string HostDown = "host.down";
    public const string HostRecovered = "host.recovered";
    public const string LinkCritical = "link.critical";
    public const string LinkNormal = "link.normal";
    public const string ScanCompleted = "scan.completed";
    public const string ScanFailed = "scan.failed";
    public const string Test = "test";

    public static readonly IReadOnlyList<NotificationEventKind> All =
    [
        new(DeviceJoined, NotificationSource.BackgroundScan, "Device joined the network", NotificationSeverity.Information),
        new(DeviceLeft, NotificationSource.BackgroundScan, "Device left the network", NotificationSeverity.Warning),
        new(NewMac, NotificationSource.BackgroundScan, "New MAC address found", NotificationSeverity.Warning),
        new(IpChanged, NotificationSource.BackgroundScan, "Device changed its IP address", NotificationSeverity.Information),
        new(HostDown, NotificationSource.Monitoring, "Monitored host down", NotificationSeverity.Error),
        new(HostRecovered, NotificationSource.Monitoring, "Monitored host recovered", NotificationSeverity.Success, Resolves: HostDown),
        new(LinkCritical, NotificationSource.Monitoring, "Latency or packet loss above the critical threshold", NotificationSeverity.Warning),
        new(LinkNormal, NotificationSource.Monitoring, "Latency and packet loss back below the critical threshold", NotificationSeverity.Success, Resolves: LinkCritical),
        new(ScanCompleted, NotificationSource.Scan, "Scan completed", NotificationSeverity.Information),
        new(ScanFailed, NotificationSource.Scan, "Scan failed", NotificationSeverity.Error),
    ];

    public static NotificationEventKind? Get(string id) => All.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.Ordinal));
}

/// <summary>
/// An event published by a module (D-122). <see cref="Target"/> is what it is about (an IP address, a host, a scan); the address
/// fields are used for rule filters and redaction.
/// </summary>
public sealed record NotificationEvent(string Type, NotificationSource Source, NotificationSeverity Severity, string Target, string Title, string Message, DateTimeOffset At)
{
    public IPAddress? Address { get; init; }

    public string Mac { get; init; } = "";

    public string HostName { get; init; } = "";

    /// <summary>Further host names the text may contain (e.g. a scan's named targets); masked like <see cref="HostName"/>.</summary>
    public IReadOnlyList<string> HostNames { get; init; } = [];
}

public enum NotificationProviderKind
{
    Ntfy,
    Webhook,
    Gotify,
    Email,
    Desktop,
}

public enum NotificationAuth
{
    None,

    /// <summary>User name and password of the referenced Credential Manager entry.</summary>
    Basic,

    /// <summary>The referenced entry's password is the access token (ntfy <c>tk_…</c>, Gotify application token).</summary>
    Token,
}

/// <summary>
/// A configured delivery target (D-122). Secrets never live here: <see cref="CredentialId"/> refers to a Credential Manager entry
/// (vault-encrypted). Persisted models use <c>set</c> accessors (D-016).
/// </summary>
public sealed record NotificationProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    public NotificationProviderKind Kind { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Server or endpoint: ntfy server root (e.g. https://ntfy.sh), Gotify server, webhook URL. Not a secret: tokens go in the credential.</summary>
    public string Url { get; set; } = "";

    /// <summary>ntfy topic ([-_A-Za-z0-9], up to 64 characters).</summary>
    public string Topic { get; set; } = "";

    public NotificationAuth Auth { get; set; }

    public Guid? CredentialId { get; set; }

    /// <summary>ntfy tags, comma-separated.</summary>
    public string Tags { get; set; } = "";

    /// <summary>ntfy click URL.</summary>
    public string ClickUrl { get; set; } = "";

    /// <summary>E-mail recipients (comma or semicolon separated); the SMTP server comes from the background scan panel (Events… → E-mail Settings…).</summary>
    public string EmailTo { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>Attempts for temporary failures (network, 429, 5xx); permanent ones (400, 401, 403, 404, 413) are never retried.</summary>
    public int MaxAttempts { get; set; } = 3;
}

/// <summary>When a configured event is delivered to which profiles (D-122). Problems alert on a transition, recoveries close them.</summary>
public sealed record NotificationRule
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>Event type ids from <see cref="NotificationCatalog"/>; a rule without types matches nothing.</summary>
    public IReadOnlyList<string> EventTypes { get; set; } = [];

    public NotificationSeverity MinSeverity { get; set; } = NotificationSeverity.Warning;

    /// <summary>Comma-separated IP addresses, CIDR blocks or host names (* and ? wildcards); empty = every target.</summary>
    public string TargetFilter { get; set; } = "";

    public IReadOnlyList<Guid> ProfileIds { get; set; } = [];

    /// <summary>No repeat of the same event for the same target and profile within this time.</summary>
    public int CooldownMinutes { get; set; } = 15;

    /// <summary>Deliver only from the Nth occurrence of the same event for a target within an hour (consecutive failures).</summary>
    public int MinOccurrences { get; set; } = 1;

    /// <summary>Send the recovery event when an alert this rule sent is resolved.</summary>
    public bool NotifyRecovery { get; set; } = true;

    /// <summary>At most this many deliveries per hour for the rule (all targets).</summary>
    public int MaxPerHour { get; set; } = 30;
}

/// <summary>Daily quiet hours (local time, may cross midnight). Critical events can be let through explicitly.</summary>
public sealed record QuietHours
{
    public bool Enabled { get; set; }

    public string Start { get; set; } = "22:00";

    public string End { get; set; } = "07:00";

    public bool AllowCritical { get; set; }
}

/// <summary>A planned maintenance period: matching events are suppressed and recorded as such.</summary>
public sealed record MaintenanceWindow
{
    public string Name { get; set; } = "";

    public DateTimeOffset Start { get; set; }

    public DateTimeOffset End { get; set; }

    /// <summary>Same syntax as <see cref="NotificationRule.TargetFilter"/>; empty = everything.</summary>
    public string TargetFilter { get; set; } = "";
}

/// <summary>Notification Center configuration (D-122). Off by default: nothing leaves the computer until the user sets it up.</summary>
public sealed record NotificationSettings
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public bool Enabled { get; set; }

    public bool Paused { get; set; }

    public int QueueCapacity { get; set; } = 1000;

    public int MaxConcurrency { get; set; } = 4;

    public int HistoryMaxEntries { get; set; } = 5000;

    public int HistoryRetentionDays { get; set; } = 30;

    /// <summary>A queued delivery older than this is not sent any more (recorded as expired).</summary>
    public int MaxPendingAgeMinutes { get; set; } = 60;

    /// <summary>More state changes of one target than this within <see cref="FlapWindowMinutes"/> = flapping: suppressed.</summary>
    public int FlapThreshold { get; set; } = 6;

    public int FlapWindowMinutes { get; set; } = 10;

    /// <summary>Replace IP and MAC addresses in sent text with "[redacted]" (external services see no internal addresses).</summary>
    public bool RedactAddresses { get; set; }

    public bool RedactHostNames { get; set; }

    public QuietHours QuietHours { get; set; } = new();

    public IReadOnlyList<MaintenanceWindow> Maintenance { get; set; } = [];

    public IReadOnlyList<NotificationProfile> Profiles { get; set; } = [];

    public IReadOnlyList<NotificationRule> Rules { get; set; } = [];

    public NotificationProfile? Profile(Guid id) => Profiles.FirstOrDefault(p => p.Id == id);

    public NotificationProfile? Profile(string name) => Profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
}
