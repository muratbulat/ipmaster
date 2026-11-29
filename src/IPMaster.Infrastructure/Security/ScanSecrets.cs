using IPMaster.Core.Scanning;
using IPMaster.Core.Security;

namespace IPMaster.Infrastructure.Security;

/// <summary>
/// The SNMP communities in <see cref="ScanSettings"/> (UDP/banner probe, router-MIB MAC method) are secrets like the query
/// communities: stored vault-protected, revealed only into the settings of a scan request (review C-14). Legacy
/// plaintext values keep working (<see cref="ISecretSource.Reveal"/> returns plain text unchanged).
/// </summary>
public static class ScanSecrets
{
    /// <summary>Protects both communities when the vault has a key; otherwise (no key on this platform yet) leaves them as they are.</summary>
    public static ScanSettings Protect(ScanSettings settings, CredentialVault vault)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(vault);
        if (!vault.CanReveal) return settings;
        string P(string v) => SecretBox.IsProtected(v) ? v : vault.Protect(v);
        return settings with { SnmpProbeCommunity = P(settings.SnmpProbeCommunity), RouterMibCommunity = P(settings.RouterMibCommunity) };
    }

    /// <summary>Plain communities for a scan or for the Options dialog. A community that cannot be decrypted (vault locked)
    /// becomes empty, so no ciphertext is ever sent on the wire.</summary>
    public static ScanSettings Reveal(ScanSettings settings, ISecretSource vault)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(vault);
        string R(string v)
        {
            try
            {
                return vault.Reveal(v);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException or FormatException)
            {
                return "";
            }
        }

        return settings with { SnmpProbeCommunity = R(settings.SnmpProbeCommunity), RouterMibCommunity = R(settings.RouterMibCommunity) };
    }

    /// <summary>
    /// Webhook URLs often carry a token: stored vault-protected like the communities when the vault has a key (audit SEC-8).
    /// A plain URL from an older settings file is protected at the next save.
    /// </summary>
    public static Core.Monitoring.BackgroundSettings ProtectWebhooks(Core.Monitoring.BackgroundSettings settings, CredentialVault vault)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(vault);
        if (!vault.CanReveal) return settings;
        Core.Monitoring.EventActions P(Core.Monitoring.EventActions a) =>
            a.WebhookUrl.Length == 0 || SecretBox.IsProtected(a.WebhookUrl) ? a : a with { WebhookUrl = vault.Protect(a.WebhookUrl) };
        return settings with { Join = P(settings.Join), Leave = P(settings.Leave), NewMac = P(settings.NewMac), IpChange = P(settings.IpChange) };
    }

    /// <summary>
    /// After the Events dialog: a URL left empty whose stored value this vault cannot decrypt (shown empty by
    /// <see cref="RevealWebhooks"/>) keeps its stored value instead of being erased (review of D-121).
    /// </summary>
    public static Core.Monitoring.BackgroundSettings KeepUnreadableWebhooks(Core.Monitoring.BackgroundSettings edited, Core.Monitoring.BackgroundSettings stored, ISecretSource vault)
    {
        ArgumentNullException.ThrowIfNull(edited);
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(vault);
        Core.Monitoring.EventActions K(Core.Monitoring.EventActions e, Core.Monitoring.EventActions s) =>
            e.WebhookUrl.Length == 0 && SecretBox.IsProtected(s.WebhookUrl) && RevealWebhooks(new() { Join = s }, vault).Join.WebhookUrl.Length == 0
                ? e with { WebhookUrl = s.WebhookUrl } : e;
        return edited with { Join = K(edited.Join, stored.Join), Leave = K(edited.Leave, stored.Leave), NewMac = K(edited.NewMac, stored.NewMac), IpChange = K(edited.IpChange, stored.IpChange) };
    }

    /// <summary>Plain webhook URLs for editing; one that cannot be decrypted (vault locked) becomes empty.</summary>
    public static Core.Monitoring.BackgroundSettings RevealWebhooks(Core.Monitoring.BackgroundSettings settings, ISecretSource vault)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(vault);
        Core.Monitoring.EventActions R(Core.Monitoring.EventActions a)
        {
            try
            {
                return a with { WebhookUrl = vault.Reveal(a.WebhookUrl) };
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException or FormatException)
            {
                return a with { WebhookUrl = "" };
            }
        }

        return settings with { Join = R(settings.Join), Leave = R(settings.Leave), NewMac = R(settings.NewMac), IpChange = R(settings.IpChange) };
    }
}
