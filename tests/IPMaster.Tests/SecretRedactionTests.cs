using IPMaster.Infrastructure.Tools;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (SEC-7): records that carry a password must not print it through the generated ToString.</summary>
public class SecretRedactionTests
{
    private const string Secret = "S3cret-pw!";

    [Fact]
    public void Ldap_profile_redacts_its_password()
    {
        var text = new LdapProfile { Server = "dc1", User = "admin", Password = Secret }.ToString();
        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.Contains("dc1", text, StringComparison.Ordinal);
        Assert.Contains("redacted", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Webhook_urls_are_stored_vault_protected_and_old_plain_ones_still_work()
    {
        // SEC-8: a webhook URL often carries a bearer token in its path or query
        if (!OperatingSystem.IsWindows()) return; // the OS-protected vault key is DPAPI
        var vault = new IPMaster.Infrastructure.Security.CredentialVault();
        vault.EnsureKey(new IPMaster.Core.Configuration.AppSettings());
        const string Url = "https://hooks.example.com/services/T000/B000/" + Secret;
        var plain = new IPMaster.Core.Monitoring.BackgroundSettings
        {
            Join = new IPMaster.Core.Monitoring.EventActions { Webhook = true, WebhookUrl = Url },
            Leave = new IPMaster.Core.Monitoring.EventActions(),
        };

        var stored = IPMaster.Infrastructure.Security.ScanSecrets.ProtectWebhooks(plain, vault);
        Assert.DoesNotContain(Secret, stored.Join.WebhookUrl, StringComparison.Ordinal);
        Assert.Equal("", stored.Leave.WebhookUrl); // empty stays empty
        Assert.Equal(stored, IPMaster.Infrastructure.Security.ScanSecrets.ProtectWebhooks(stored, vault)); // idempotent
        Assert.Equal(Url, IPMaster.Infrastructure.Security.ScanSecrets.RevealWebhooks(stored, vault).Join.WebhookUrl);
        Assert.Equal(Url, IPMaster.Infrastructure.Security.ScanSecrets.RevealWebhooks(plain, vault).Join.WebhookUrl); // legacy plain text
    }

    [Fact]
    public void Saving_the_events_dialog_keeps_a_webhook_url_this_vault_cannot_read()
    {
        // review of D-121: an undecryptable URL is shown empty; saving the dialog unchanged must not erase it
        if (!OperatingSystem.IsWindows()) return;
        var vault = new IPMaster.Infrastructure.Security.CredentialVault();
        vault.EnsureKey(new IPMaster.Core.Configuration.AppSettings());
        var stored = new IPMaster.Core.Monitoring.BackgroundSettings { Join = new IPMaster.Core.Monitoring.EventActions { WebhookUrl = vault.Protect("https://hooks.example.com/" + Secret) } };
        var locked = new IPMaster.Infrastructure.Security.CredentialVault(); // no key: cannot decrypt
        var shown = IPMaster.Infrastructure.Security.ScanSecrets.RevealWebhooks(stored, locked);
        Assert.Equal("", shown.Join.WebhookUrl);

        var kept = IPMaster.Infrastructure.Security.ScanSecrets.KeepUnreadableWebhooks(shown, stored, locked);
        Assert.Equal(stored.Join.WebhookUrl, kept.Join.WebhookUrl);
        var typed = shown with { Join = shown.Join with { WebhookUrl = "https://new.example.com/x" } };
        Assert.Equal("https://new.example.com/x", IPMaster.Infrastructure.Security.ScanSecrets.KeepUnreadableWebhooks(typed, stored, locked).Join.WebhookUrl); // a new entry wins
    }

    [Fact]
    public void Credential_manager_row_redacts_its_password()
    {
        var row = new IPMaster.Desktop.Views.CredentialManagerWindow.Row(null!, "admin", Secret, "comment", "tag");
        Assert.DoesNotContain(Secret, row.ToString(), StringComparison.Ordinal);
    }
}
