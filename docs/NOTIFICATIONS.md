# Notification Center

IPMaster can send alerts about events on your network to your phone, chat or mail. It runs inside IPMaster and needs no
extra software. Notifications are **off** until you turn them on, and nothing leaves the computer until you add a provider
profile and a rule.

Open it with **Options → Notification Center**. The command line uses the same settings (`IPMaster --cli /notify`).

## How it works

1. A module publishes an **event** (see the table below).
2. **Rules** decide which events go to which **provider profiles**: event types, minimum severity, targets (IP addresses,
   CIDR blocks, host-name wildcards), cooldown, consecutive occurrences, recovery, and a per-hour cap.
3. Events wait in a **bounded queue**. A few workers deliver them and retry temporary failures with back-off.
4. Every outcome goes into the **History**: delivered, failed, suppressed (with the reason), dropped (queue full),
   expired, or cancelled at shutdown.

Delivery never blocks scanning, monitoring or the window. When the queue is full, new events are dropped. They are
counted and recorded, never lost without a trace.

## Events

| Event | Source | Default severity |
|---|---|---|
| Device joined / left the network, new MAC address, IP address changed | Background scanning | Information / Warning |
| Monitored host down / recovered | Live monitoring | Error / Success |
| Latency or packet loss above / back below the critical threshold | Live monitoring | Warning / Success |
| Scan completed / failed | Interactive scan, `/auto` | Information / Error |

Monitoring events fire on **transitions**, not on every failed ping. The first check of a host only sets its baseline,
so starting IPMaster or monitoring does not cause a burst of alerts. A recovery is sent only when its alert was sent.
After **Stop All Monitoring** no monitoring event is produced, and the Notification Center never restarts monitoring.

## Providers

| Provider | Status | Notes |
|---|---|---|
| ntfy | Available | Public ntfy.sh or a self-hosted server; topic; no auth, Basic, or access token (`tk_…`); priority 1–5 from the severity; tags; click URL. Messages are cut at 4,096 bytes. |
| Webhook (JSON) | Available | One JSON POST: source, type, severity, title, message, timestamp. Optional Basic or Bearer auth. |
| Gotify | Available | `POST /message` with the application token in `X-Gotify-Key`; priority 0–10 from the severity. |
| E-mail (SMTP) | Available | Uses the SMTP server set in the background scan panel: Events… → E-mail Settings…. |
| Desktop notification | Desktop app only | The notification-area message (Windows shows it as a system notification). |
| Apprise API, Telegram, Microsoft Teams, Discord, Slack, Pushover, MQTT, Syslog | Planned | Not in this build. They are listed as planned and cannot be chosen. |

Severity mapping: ntfy Trace 1, Information 2, Success 3, Warning and Error 4, Critical 5. Gotify Trace 0, Information 2,
Success 3, Warning 5, Error 7, Critical 10.

Delivery results:
- **Never retried** (permanent): 400, 401, 403, 404 and 413.
- **Retried** (temporary): 408, 425, 429 and 5xx, plus network errors and timeouts. Each profile retries up to its
  maximum attempts, with exponential back-off and jitter (2 s doubling, at most 60 s). A server's `Retry-After` is
  respected, up to 5 minutes.
- **Redirects:** a 3xx is reported and never followed.

## Noise reduction

- **Cooldown**: the same event for the same target and profile is sent at most once per cooldown. The key is rule,
  target, event type and profile.
- **Consecutive occurrences**: deliver only from the Nth occurrence within an hour.
- **Flapping**: a target that changes state more than the threshold within the window is suppressed.
- **Per-rule cap**: at most N deliveries per hour.
- **Maintenance windows**: matching targets are suppressed during the window.
- **Quiet hours**: may cross midnight. Critical events pass only if you allow them.
- **Pause**: everything is suppressed and recorded.

Every suppression appears in the History with its reason.

## Command line

```text
IPMaster --cli /notify                       status (also :providers, :profiles, :history, :failed, :queue; add /json)
IPMaster --cli /notifytest:NAME              test message to one profile now
IPMaster --cli /notifysend:NAME /title:"Disk" /message:"C: below 5 %"
IPMaster --cli /auto /range:10.0.0.0/24 /notifyprofile:NAME   scan summary to one profile
```

Exit code 7 means the notification was not delivered. A profile refers to a Credential Manager entry, so no secret is
ever typed on the command line. `/auto` and `/live` deliver their queued notifications before the process ends: they
wait up to 5 seconds, and anything left is recorded as cancelled.

## Privacy

- **Public ntfy.sh**: your messages pass through a third-party service. ntfy.sh also forwards them to Firebase Cloud
  Messaging (and Apple's push service for iOS) to wake phones. Anyone who knows a topic name can read it, so choose a long,
  random topic, or better, use a self-hosted server with access control.
- **Redaction**: Settings → *Redact addresses* replaces IP and MAC addresses in sent text with `[redacted]`. *Redact host
  names* does the same for the event's host name. The History stores the redacted text.
- Events contain only what the message says (address, host name, state, latency). Results, credentials and settings are
  never sent.

## Security assessment

- **Credentials**: passwords and tokens live in the Credential Manager, which is vault-encrypted (DPAPI or a master
  password). Profiles store only the entry's id. Credentials never appear in logs, the History, exports or the CLI.
  A credential containing a line break is refused, which prevents header injection.
- **Transport**:
  - Certificate checks are always on, and a failed check is reported, never bypassed.
  - Credentials are sent only over HTTPS. Plain HTTP is allowed only to a loopback or private IP address, for
    self-hosted servers on the LAN.
  - URLs with an embedded user name or password are refused.
  - The system proxy is used.
- **Proxy:** credentials over plain HTTP are refused when the system proxy would carry that address.
- **Displayed endpoints:** the window and the CLI show only `scheme://host:port`. A URL path or query (where many webhooks
  keep a token) and most of an ntfy topic are hidden. Profile URLs are stored as plain settings text, so put tokens in a
  credential rather than in the URL.
- **Robustness:** a provider or library error is a recorded failure and never stops delivery. Host-name wildcards are
  matched in linear time, so a device-supplied name cannot stall rule matching.
- **Redirects** are never followed, so an `Authorization` header can't be forwarded to another host.
- **Payloads** are JSON (no header-built messages), UTF-8, and size-limited. Server error text is shown on one line,
  with at most 200 characters.
- **No inbound listener and no remote commands**: nothing that comes back from a provider is executed. There are no
  attachments in this build.
- **External services are opt-in**: notifications are off by default, and every profile is created by the user.
- **Delivery semantics**: retries are at least once. A server that accepted a message but whose answer was lost may get
  it twice.

## Limits of this build

- The rule engine's state (cooldowns, open alerts) is kept in memory. After a restart, an alert that was open is
  forgotten: its recovery is not sent, and the first check sets a fresh baseline.
- There is no persistent offline queue. Undelivered items are recorded in the History and can be retried from there.
- The desktop app and the command line can share the history file. Writes take a cross-process lock, and a compaction
  merges lines the other process appended (waiting at most 2 s for the lock).
- The History keeps at most 5,000 entries by default (100–100,000), for 30 days by default.
