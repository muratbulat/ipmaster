using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;
using IPMaster.Desktop.Views;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Tests;

/// <summary>D-137: the compact SMTP Client Tester results (stage, status, code, duration) and the derived envelope.</summary>
public class SmtpTesterResultTests
{
    private static StageResult S(SmtpStage s, StageOutcome o, string summary = "ok", string? explanation = null, string? response = null) =>
        new(s, o, TimeSpan.FromMilliseconds(12), summary, explanation, response);

    private static SmtpTestReport Report(SmtpOperation op, IReadOnlyList<StageResult> stages, IReadOnlyList<RecipientResult>? rcpts = null, string? queue = null, bool data = false) =>
        new(op, stages, rcpts ?? [], TimeSpan.FromMilliseconds(420), null, queue, data);

    private static readonly StageResult[] ConnectionOk =
    [
        S(SmtpStage.Dns, StageOutcome.Success), S(SmtpStage.Tcp, StageOutcome.Success), S(SmtpStage.Greeting, StageOutcome.Success),
        S(SmtpStage.Tls, StageOutcome.Success), S(SmtpStage.Authentication, StageOutcome.Skipped, "Authentication: None."),
        S(SmtpStage.Recipients, StageOutcome.Skipped, "Not part of Test Connection."), S(SmtpStage.Submission, StageOutcome.Skipped, "Not part of Test Connection."),
    ];

    [Fact]
    public void Only_the_stages_that_ran_are_listed()
    {
        var rows = SmtpTesterViewModel.StageRows(Report(SmtpOperation.Connection, ConnectionOk)).ToList();
        Assert.Equal(["DNS resolution", "TCP connection", "Greeting and EHLO", "TLS negotiation"], rows.Select(r => r.Stage));
        Assert.All(rows, r => Assert.Equal(("✔ Passed", "", "12 ms"), (r.Status, r.Detail, r.Duration)));

        // a skipped TLS stage stays: the session was not encrypted
        var plain = ConnectionOk.Select(s => s.Stage == SmtpStage.Tls ? S(SmtpStage.Tls, StageOutcome.Skipped, "Security: None.") : s).ToList();
        Assert.Contains(SmtpTesterViewModel.StageRows(Report(SmtpOperation.Connection, plain)), r => r.Stage == "TLS negotiation" && r.Status == "– Skipped");
    }

    [Fact]
    public void A_failed_stage_shows_its_code_and_one_actionable_explanation()
    {
        var failed = S(SmtpStage.Authentication, StageOutcome.Failed, "535 5.7.8 Authentication credentials invalid", "Check the username and password.", "535 5.7.8 Authentication credentials invalid");
        var stages = ConnectionOk.Take(4).Append(failed).ToList();
        var row = SmtpTesterViewModel.StageRows(Report(SmtpOperation.Connection, stages)).Last();
        Assert.Equal(("✖ Failed", "535 5.7.8"), (row.Status, row.Code));
        Assert.Equal("535 5.7.8 Authentication credentials invalid" + Environment.NewLine + "Check the username and password.", row.Detail); // the reply is not repeated

        var (headline, note, state) = SmtpTesterViewModel.Outcome(Report(SmtpOperation.Connection, stages));
        Assert.StartsWith("✖ Connection test failed: authentication", headline, StringComparison.Ordinal);
        Assert.Equal(("", "error"), (note, state));
    }

    [Theory]
    [InlineData("550 5.7.1 Relaying denied", "550 5.7.1")]
    [InlineData("250-mail.example.test Hello", "250")]
    [InlineData("421 Service not available", "421")]
    [InlineData("Connection reset by peer", "")]
    [InlineData(null, "")]
    public void Reply_codes_come_from_the_first_line(string? response, string code) => Assert.Equal(code, SmtpTesterViewModel.ReplyCode(response));

    [Fact]
    public void Server_acceptance_is_never_reported_as_delivery()
    {
        var sent = ConnectionOk.Take(5).Append(S(SmtpStage.Recipients, StageOutcome.Success)).Append(S(SmtpStage.Submission, StageOutcome.Success, response: "250 2.0.0 Ok: queued as ABC123")).ToList();
        var ok = new RecipientResult("a@lab.test", true, 250, "2.1.5", "250 2.1.5 Ok", null);
        var (headline, note, state) = SmtpTesterViewModel.Outcome(Report(SmtpOperation.Send, sent, [ok], queue: "ABC123"));
        Assert.StartsWith("✔ Accepted by the server", headline, StringComparison.Ordinal);
        Assert.Contains("queue id ABC123", note, StringComparison.Ordinal);
        Assert.Contains("does not confirm delivery to the mailbox", note, StringComparison.Ordinal);
        Assert.Equal("success", state);

        var no = new RecipientResult("b@lab.test", false, 550, "5.1.1", "550 5.1.1 No such user", "The mailbox does not exist.");
        var allOk = SmtpTesterViewModel.Outcome(Report(SmtpOperation.Recipients, sent, [ok]));
        Assert.StartsWith("✔ Recipient accepted", allOk.Headline, StringComparison.Ordinal);
        Assert.Contains("No message was sent", allOk.Note, StringComparison.Ordinal);
        var refused = sent.Select(s => s.Stage == SmtpStage.Recipients ? S(SmtpStage.Recipients, StageOutcome.Failed, "1 of 2 accepted") : s).ToList();
        var partial = SmtpTesterViewModel.Outcome(Report(SmtpOperation.Recipients, refused, [ok, no]));
        Assert.Equal(("error", true), (partial.State, partial.Headline.StartsWith("✖ 1 of 2 recipients rejected", StringComparison.Ordinal)));

        Assert.Equal(("", "250 2.1.5"), (SmtpTesterViewModel.RecipientRow(ok).Detail, SmtpTesterViewModel.RecipientRow(ok).Code));
        Assert.Equal("Server reply: 550 5.1.1 No such user" + Environment.NewLine + "The mailbox does not exist.", SmtpTesterViewModel.RecipientRow(no).Detail);
    }

    [Fact]
    public void A_failed_send_says_whether_anything_was_submitted()
    {
        var stages = ConnectionOk.Take(5).Append(S(SmtpStage.Recipients, StageOutcome.Failed, "No recipient was accepted.")).Append(S(SmtpStage.Submission, StageOutcome.Failed, "Not submitted (no recipients).")).ToList();
        var (headline, note, _) = SmtpTesterViewModel.Outcome(Report(SmtpOperation.Send, stages));
        Assert.StartsWith("✖ Test email failed: envelope", headline, StringComparison.Ordinal);
        Assert.Equal("Nothing was submitted.", note);
    }
}

[Collection("Headless UI")]
public class SmtpTesterWindowTests
{
    private static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public void Both_tools_have_commands_and_the_client_tester_keeps_its_id()
    {
        var entry = Assert.Single(MainWindow.ToolEntries, t => t.Id == "tools.smtp-client-tester");
        Assert.Equal(("Network Services", "_SMTP Tools…"), (entry.Category, entry.Header));
        Assert.Single(MainWindow.ToolShortcuts, t => t.Id == "tools.smtp-tools.mail-capture");
        Assert.Equal("tools.smtp-tools.mail-capture", IPMaster.Core.Configuration.ActionIds.FromLegacy["Tools/SMTP Tools/Server & Mail Capture"]);
        Assert.Equal("tools.smtp-client-tester", IPMaster.Core.Configuration.ActionIds.FromLegacy["Tools/SMTP Client Tester"]);
    }

    [Fact]
    public Task Capture_server_receives_what_the_client_tester_sends() => HeadlessUi.RunAsync(async () =>
    {
        var command = MainWindow.ToolShortcuts.Single(t => t.Id == "tools.smtp-tools.mail-capture");
        var w = Assert.IsType<SmtpToolsWindow>(command.Open(null!, HeadlessUi.Vm));
        Assert.Equal(SmtpToolsWindow.CaptureTab, w.Tabs.SelectedIndex);
        var capture = w.Capture.ViewModel;
        w.Height = 900;
        w.Show();
        try
        {
            UiDesignSystemTests.Dispatch();
            Assert.False(capture.IsRunning); // never starts by itself
            HeadlessUi.Snapshot(w, "SMTP Tools capture - stopped");

            // a non-loopback address needs a confirmation; declining starts nothing
            capture.ListenAddress = "0.0.0.0";
            capture.Port = FreePort();
            string? asked = null;
            capture.ConfirmExposure = q =>
            {
                asked = q;
                return Task.FromResult(false);
            };
            await capture.StartAsync();
            Assert.Contains("every network interface", asked, StringComparison.Ordinal);
            Assert.DoesNotContain("clear text", asked, StringComparison.Ordinal);
            Assert.False(capture.IsRunning);
            // authentication without TLS on an exposed address: the question names the cleartext password
            capture.RequireAuthentication = true;
            capture.UserName = "lab";
            capture.Password = "lab-only";
            await capture.StartAsync();
            Assert.Contains("password in clear text", asked, StringComparison.Ordinal);
            Assert.False(capture.IsRunning);
            capture.RequireAuthentication = false;

            capture.ListenAddress = "127.0.0.1";
            await capture.StartAsync();
            Assert.True(capture.IsRunning, capture.ValidationText);
            Assert.StartsWith("● Listening on 127.0.0.1:", capture.Status, StringComparison.Ordinal);

            // one click: the client tester points at the capture server and sends to it
            w.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Test with client tester").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            UiDesignSystemTests.Dispatch();
            var tester = w.Tester.ViewModel;
            Assert.Equal(SmtpToolsWindow.ClientTab, w.Tabs.SelectedIndex);
            Assert.Equal(("127.0.0.1", (decimal?)capture.Endpoint!.Port, (int)SmtpConnectionSecurity.None), (tester.Server, tester.Port, tester.SecurityIndex));
            tester.To = "first@example.test, second@example.test";
            tester.ConfirmSend = _ => Task.FromResult<SmtpSendDecision?>(new SmtpSendDecision(false));
            await tester.SendAsync();
            Assert.StartsWith("✔ Accepted by the server", tester.Headline, StringComparison.Ordinal);

            for (var i = 0; i < 100 && capture.Messages.Count == 0; i++)
            {
                UiDesignSystemTests.Dispatch();
                await Task.Delay(20);
            }

            var row = Assert.Single(capture.Messages);
            Assert.Equal(["first@example.test", "second@example.test"], row.Mail.EnvelopeTo);
            capture.Selected = row;
            for (var i = 0; i < 100 && capture.Content is null; i++)
            {
                UiDesignSystemTests.Dispatch();
                await Task.Delay(20);
            }

            Assert.Contains("diagnostic message", capture.Content!.Text, StringComparison.Ordinal);

            // the capture server's lab settings stay behind when the tester goes back to a real server
            tester.SecurityIndex = (int)SmtpConnectionSecurity.None;
            tester.ValidateCertificate = false;
            tester.AllowPlaintextAuth = true;
            tester.Server = "mail.example.test";
            Assert.Equal((true, false), (tester.ValidateCertificate, tester.AllowPlaintextAuth));
            tester.Server = "127.0.0.1";
            w.Tabs.SelectedIndex = SmtpToolsWindow.CaptureTab;
            capture.Search = "nomatch";
            Assert.Empty(capture.Messages);
            capture.Search = "";
            capture.Selected = capture.Messages[0];
            foreach (var e in w.GetVisualDescendants().OfType<Expander>()) e.IsExpanded = true;
            foreach (var variant in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
            {
                HeadlessUi.SetTheme(variant);
                UiDesignSystemTests.Dispatch();
                HeadlessUi.Snapshot(w, $"SMTP Tools capture - {variant}");
                UiDesignSystemTests.AssertNoActionCutOff(w, "SMTP Tools capture");
            }

            await capture.StopAsync();
            Assert.False(capture.IsRunning);
            capture.Clear();
            UiDesignSystemTests.Dispatch();
            Assert.Empty(capture.Messages);
        }
        finally
        {
            w.Close();
            HeadlessUi.SetTheme(Avalonia.Styling.ThemeVariant.Default);
        }
    });

    [Fact]
    public Task Envelope_addresses_come_from_the_message_fields_until_set() => HeadlessUi.Run(() =>
    {
        using var vm = new SmtpTesterViewModel(HeadlessUi.Vm, new SmtpClientTester());
        Assert.Equal(("Automatic: the From address", "Automatic: To, Cc and Bcc"), (vm.EnvelopeSenderAuto, vm.EnvelopeRecipientsAuto));
        vm.From = "Lab <sender@lab.test>";
        vm.To = "a@lab.test";
        vm.Cc = "b@lab.test";
        vm.Bcc = "c@lab.test; a@lab.test";
        Assert.Equal(("Automatic: sender@lab.test", "Automatic: a@lab.test, b@lab.test, c@lab.test"), (vm.EnvelopeSenderAuto, vm.EnvelopeRecipientsAuto));
        Assert.False(vm.HasEnvelopeOverride);
        Assert.True(vm.HasMoreMessageOptions);
        Assert.Equal("", vm.EnvelopeNotes);

        vm.EnvelopeRecipients = "x@lab.test";
        Assert.True(vm.HasEnvelopeOverride);
        Assert.Contains("Bcc addresses receive nothing", vm.EnvelopeNotes, StringComparison.Ordinal);
        Assert.Equal(["x@lab.test"], SmtpMessages.Build(vm.Template(), false, out _, createMessage: false).Recipients.Select(r => r.Address));
    });

    [Fact]
    public Task Tests_against_a_loopback_server_show_compact_results() => HeadlessUi.RunAsync(async () =>
    {
        await using var server = new SmtpFixture();
        server.RejectRecipients.Add("nobody@lab.test");
        var entry = MainWindow.ToolEntries.Single(t => t.Id == "tools.smtp-client-tester");
        var w = Assert.IsType<SmtpToolsWindow>(entry.Open(null!, HeadlessUi.Vm));
        Assert.Equal(("SMTP Tools", SmtpToolsWindow.ClientTab), (w.Title, w.Tabs.SelectedIndex));
        var vm = w.Tester.ViewModel;
        w.Height = 1100;
        w.Show();
        try
        {
            UiDesignSystemTests.Dispatch();
            Expander Section(string name) => w.GetVisualDescendants().OfType<Expander>().Single(e => AutomationProperties.GetName(e) == name);
            Assert.All(["Connection options", "More message options", "SMTP envelope", "SMTP session log"], n => Assert.False(Section(n).IsExpanded));
            Assert.Equal(["Test connection", "Test recipients", "Send test email", "Cancel"],
                w.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string).Where(s => s is "Test connection" or "Test recipients" or "Send test email" or "Cancel"));
            HeadlessUi.Snapshot(w, "SMTP Client Tester - empty");

            vm.Server = "127.0.0.1";
            vm.Port = server.Port;
            vm.SecurityIndex = (int)SmtpConnectionSecurity.None;
            vm.From = "IPMaster <tester@lab.test>";
            vm.To = "alice@lab.test, nobody@lab.test";
            vm.GenerateTestMessage();
            await vm.TestConnectionAsync();
            UiDesignSystemTests.Dispatch();
            Assert.StartsWith("✔ Connection test passed", vm.Headline, StringComparison.Ordinal);
            Assert.Equal(["DNS resolution", "TCP connection", "Greeting and EHLO", "TLS negotiation"], vm.Stages.Select(s => s.Stage));
            Assert.Contains("EHLO", vm.LogText, StringComparison.Ordinal);
            HeadlessUi.Snapshot(w, "SMTP Client Tester - connection passed");

            await vm.TestRecipientsAsync();
            UiDesignSystemTests.Dispatch();
            Assert.StartsWith("✖ 1 of 2 recipients rejected", vm.Headline, StringComparison.Ordinal);
            Assert.Equal([true, false], vm.Recipients.Select(r => r.Accepted));
            Assert.DoesNotContain("DATA", vm.LogText.Split('\n').Where(l => l.Contains(" C: ", StringComparison.Ordinal)), StringComparer.Ordinal);

            vm.ConfirmSend = _ => Task.FromResult<SmtpSendDecision?>(new SmtpSendDecision(SendToAcceptedOnly: true));
            await vm.SendAsync();
            UiDesignSystemTests.Dispatch();
            Assert.StartsWith("⚠ Accepted for 1 of 2 recipients", vm.Headline, StringComparison.Ordinal);
            Assert.Contains("does not confirm delivery", vm.Note, StringComparison.Ordinal);
            Assert.DoesNotContain("Relay", vm.Stages.Single(s => s.Stage.StartsWith("Envelope", StringComparison.Ordinal)).Detail, StringComparison.Ordinal); // said once, in the recipients table
            HeadlessUi.Snapshot(w, "SMTP Client Tester - partial send");

            vm.EhloName = "client.lab.test"; // a value in a collapsed section opens it
            vm.EnvelopeSender = "bounce@lab.test";
            UiDesignSystemTests.Dispatch();
            Assert.True(Section("Connection options").IsExpanded);
            Assert.True(Section("SMTP envelope").IsExpanded);
            Assert.True(Section("More message options").IsExpanded is false);

            foreach (var e in w.GetVisualDescendants().OfType<Expander>()) e.IsExpanded = true;
            vm.AuthIndex = (int)SmtpAuthMode.UsernamePassword;
            foreach (var variant in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
            {
                HeadlessUi.SetTheme(variant);
                UiDesignSystemTests.Dispatch();
                HeadlessUi.Snapshot(w, $"SMTP Client Tester expanded - {variant}");
                UiDesignSystemTests.AssertNoActionCutOff(w, "SMTP Client Tester expanded");
            }
        }
        finally
        {
            w.Close();
            HeadlessUi.SetTheme(Avalonia.Styling.ThemeVariant.Default);
        }
    });
}
