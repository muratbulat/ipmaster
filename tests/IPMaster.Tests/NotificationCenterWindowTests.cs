using System.Collections;
using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.VisualTree;
using IPMaster.Core.Configuration;
using IPMaster.Core.Notifications;
using IPMaster.Desktop.Views;
using IPMaster.Infrastructure.Notifications;

namespace IPMaster.Tests;

/// <summary>D-122: the Notification Center window, headless, with a scripted provider (no network) and settings in memory.</summary>
[Collection("Headless UI")]
public class NotificationCenterWindowTests
{
    private sealed class ScriptedProvider : INotificationProvider
    {
        public readonly ConcurrentQueue<NotificationProfile> Sent = new();

        public NotificationDeliveryResult Next { get; set; } = NotificationDeliveryResult.Ok("Accepted.", 200);

        public NotificationProviderKind Kind => NotificationProviderKind.Ntfy;

        public NotificationProviderCapabilities Capabilities => new(Kind, "ntfy", true, "", UsesHttp: true);

        public string? Validate(NotificationProfile profile) => profile.Topic.Length == 0 ? "The topic is empty." : null;

        public Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct)
        {
            Sent.Enqueue(profile);
            return Task.FromResult(Next);
        }
    }

    private sealed class Lab : IDisposable
    {
        public readonly ScriptedProvider Provider = new();
        public readonly NotificationService Service;
        public AppSettings Settings;
        public readonly NotificationProfile Phone = new() { Name = "Phone", Kind = NotificationProviderKind.Ntfy, Url = "https://ntfy.example.test", Topic = "ipm-test" };

        public Lab()
        {
            var rule = new NotificationRule { Name = "Down", EventTypes = [NotificationCatalog.HostDown], ProfileIds = [Phone.Id] };
            Settings = new AppSettings { Notifications = new NotificationSettings { Profiles = [Phone], Rules = [rule] } };
            Service = new NotificationService([Provider], new NotificationHistory(null)) { Settings = () => Settings };
        }

        // never started here, so stopping returns at once
        public void Dispose() => Service.DisposeAsync().AsTask().GetAwaiter().GetResult();

        public NotificationCenterWindow Window() => new(Service, () => Settings, change =>
        {
            Settings = change(Settings);
            return Task.CompletedTask;
        });
    }

    private static List<T> Rows<T>(DataGrid g) => [.. (g.ItemsSource as IEnumerable)?.OfType<T>() ?? []];

    [Fact]
    public Task Window_lists_the_seeded_profiles_and_rules_and_renders_every_tab() => HeadlessUi.Run(() =>
    {
        using var lab = new Lab();
        foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            HeadlessUi.SetTheme(variant);
            var w = lab.Window();
            w.Show();
            try
            {
                var profile = Assert.Single(Rows<NotificationCenterWindow.ProfileRow>(w.ProfilesGrid));
                Assert.Equal("Phone", profile.Name);
                Assert.Equal("https://ntfy.example.test/ipm…", profile.Endpoint);
                var rule = Assert.Single(Rows<NotificationCenterWindow.RuleRow>(w.RulesGrid));
                Assert.Equal("Phone", rule.Profiles);
                Assert.Contains("Monitored host down", rule.Events, StringComparison.Ordinal);
                for (var tab = 0; tab < w.Tabs.ItemCount; tab++)
                {
                    w.Tabs.SelectedIndex = tab;
                    w.Width = w.MinWidth;
                    w.Height = w.MinHeight;
                    UiDesignSystemTests.Dispatch();
                    HeadlessUi.Snapshot(w, $"Notification Center tab {tab} - {variant} - minimum size");
                    UiDesignSystemTests.AssertNoActionCutOff(w, $"Notification Center tab {tab}");
                }

                // nothing about a secret: the providers tab points to the Credential Manager
                w.Tabs.SelectedIndex = 1;
                UiDesignSystemTests.Dispatch();
                Assert.Contains(w.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("Credential Manager", StringComparison.Ordinal) == true);
            }
            finally
            {
                w.Close();
            }
        }

        HeadlessUi.SetTheme(ThemeVariant.Default);
    });

    [Fact]
    public Task Saving_a_rule_updates_the_settings_and_the_grid_and_an_invalid_rule_is_refused() => HeadlessUi.RunAsync(async () =>
    {
        using var lab = new Lab();
        var w = lab.Window();
        w.Show();
        try
        {
            Assert.NotNull(await w.SaveRuleAsync(new NotificationRule { Name = "No events", ProfileIds = [lab.Phone.Id] }));
            Assert.Single(lab.Settings.Notifications.Rules);

            var added = new NotificationRule { Name = "  Scans  ", EventTypes = [NotificationCatalog.ScanFailed], ProfileIds = [lab.Phone.Id], TargetFilter = " 10.0.0.0/24 " };
            Assert.Null(await w.SaveRuleAsync(added));
            var saved = lab.Settings.Notifications.Rules.Single(r => r.Id == added.Id);
            Assert.Equal("Scans", saved.Name);
            Assert.Equal("10.0.0.0/24", saved.TargetFilter);
            Assert.Equal(2, Rows<NotificationCenterWindow.RuleRow>(w.RulesGrid).Count);

            // an edit replaces by id
            Assert.Null(await w.SaveRuleAsync(saved with { CooldownMinutes = 5 }));
            Assert.Equal(5, lab.Settings.Notifications.Rules.Single(r => r.Id == added.Id).CooldownMinutes);
            Assert.Equal(2, lab.Settings.Notifications.Rules.Count);

            // a profile goes through the provider's validation
            Assert.Equal("The topic is empty.", await w.SaveProfileAsync(lab.Phone with { Id = Guid.NewGuid(), Name = "Other", Topic = "" }));
            Assert.Contains("already called", await w.SaveProfileAsync(lab.Phone with { Id = Guid.NewGuid() }), StringComparison.Ordinal);
            Assert.Contains("Credential Manager", await w.SaveProfileAsync(lab.Phone with { Auth = NotificationAuth.Token }), StringComparison.Ordinal);
        }
        finally
        {
            w.Close();
        }
    });

    [Fact]
    public Task History_filters_by_status() => HeadlessUi.Run(() =>
    {
        using var lab = new Lab();
        var now = DateTimeOffset.UtcNow;
        foreach (var (status, i) in new[] { NotificationStatus.Delivered, NotificationStatus.Failed, NotificationStatus.Failed, NotificationStatus.Suppressed }.Select((s, i) => (s, i)))
        {
            lab.Service.History.Add(new NotificationRecord { At = now.AddMinutes(i), Type = NotificationCatalog.HostDown, Target = "10.0.0." + i, Profile = "Phone", ProfileId = lab.Phone.Id, Status = status, Detail = "d" + i });
        }

        var w = lab.Window();
        w.Show();
        try
        {
            UiDesignSystemTests.Dispatch();
            var all = Rows<NotificationCenterWindow.HistoryRow>(w.HistoryGrid);
            Assert.Equal(4, all.Count);
            Assert.Equal("10.0.0.3", all[0].Target); // newest first
            w.HistoryStatusFilter.SelectedItem = nameof(NotificationStatus.Failed);
            var failed = Rows<NotificationCenterWindow.HistoryRow>(w.HistoryGrid);
            Assert.Equal(2, failed.Count);
            Assert.All(failed, r => Assert.Equal("Failed", r.Status));
            Assert.Equal(3, w.HistoryCsv().Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length); // header + what the grid shows
        }
        finally
        {
            w.Close();
        }
    });

    [Fact]
    public Task Send_test_uses_the_provider_reports_the_result_and_records_it() => HeadlessUi.RunAsync(async () =>
    {
        using var lab = new Lab();
        var w = lab.Window();
        w.Show();
        try
        {
            w.ProfilesGrid.SelectedIndex = 0;
            await w.SendTestAsync();
            Assert.True(lab.Provider.Sent.TryDequeue(out var sent));
            Assert.Equal(lab.Phone.Id, sent.Id);
            Assert.Equal(1, sent.MaxAttempts); // a test is one attempt
            Assert.Contains("delivered", w.StatusLine.Text, StringComparison.Ordinal);
            Assert.True(w.SendTestButton.IsEnabled);
            Assert.Single(lab.Service.History.Items, r => r.Status == NotificationStatus.Delivered);

            lab.Provider.Next = NotificationDeliveryResult.Fail("HTTP 403: forbidden.", permanent: true, 403);
            await w.SendTestAsync();
            Assert.Contains("failed", w.StatusLine.Text, StringComparison.Ordinal);
            Assert.Contains("403", w.StatusLine.Text, StringComparison.Ordinal);
            Assert.Contains("Failed", Rows<NotificationCenterWindow.ProfileRow>(w.ProfilesGrid).Single().LastResult, StringComparison.Ordinal);
        }
        finally
        {
            w.Close();
        }
    });
}
