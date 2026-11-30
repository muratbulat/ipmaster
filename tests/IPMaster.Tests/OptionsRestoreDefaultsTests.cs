using IPMaster.Core.Configuration;
using IPMaster.Core.Management;
using IPMaster.Core.Monitoring;
using IPMaster.Core.Results;
using IPMaster.Core.Scanning;
using IPMaster.Core.Security;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;

namespace IPMaster.Tests;

/// <summary>D-124: Options → Restore Defaults resets the options only; everything that is not an option stays.</summary>
public class OptionsRestoreDefaultsTests
{
    private static readonly ScanProbes Probes = new(new FakeIcmp(), new FakeArp(), new FakeDns());

    [Fact]
    public void Restore_defaults_resets_every_option_and_keeps_ranges_credentials_profiles_and_applications()
    {
        var credential = new StoredCredential { UserName = @"MURAT\svc-inventory", Tag = "wmi" };
        var custom = new AppSettings
        {
            Ranges = [new RangeEntry { Target = "10.20.0.0/24" }],
            Credentials = [credential],
            Tools = new ToolSettings { KmsProfiles = [new KmsProfile { Name = "Head office", Server = "kms01.murat.local" }] },
            Applications = new ApplicationSettings { Applications = [new ExternalApplication { Name = "RDP", CommandLine = "mstsc /v:%0" }] },
            Scan = new ScanSettings { PingTimeoutMs = 4321, TcpPorts = "8443", ScanTcpPorts = true, ResolveHostNames = false, WorkstationCredentialId = credential.Id, SnmpProbeCommunity = "s3cret" },
            View = new ViewSettings { MacFormat = MacFormat.Colons, CsvProtectFormulas = false, FontFamily = "Consolas", DarkMode = true },
            Monitoring = new MonitoringSettings { GoodLatencyMs = 7, CriticalLatencyMs = 9 },
            Background = new BackgroundSettings { Concurrency = 7 },
            ConfirmationThreshold = 1024,
        };
        var vm = new OptionsViewModel(custom, Probes);
        var macCount = vm.MacMethods.Count;

        vm.RestoreDefaultsCommand.Execute(null);
        var r = vm.ToSettings();

        // options: back to the defaults
        var d = new AppSettings();
        Assert.Equal(d.Scan.PingTimeoutMs, r.Scan.PingTimeoutMs);
        Assert.Equal(d.Scan.TcpPorts, r.Scan.TcpPorts);
        Assert.Equal(d.Scan.ScanTcpPorts, r.Scan.ScanTcpPorts);
        Assert.Equal(d.Scan.ResolveHostNames, r.Scan.ResolveHostNames);
        Assert.Equal(d.Scan.SnmpProbeCommunity, r.Scan.SnmpProbeCommunity);
        Assert.Null(r.Scan.WorkstationCredentialId); // the current account again; the credential itself stays
        Assert.Equal(d.View.MacFormat, r.View.MacFormat);
        Assert.Equal(d.View.CsvProtectFormulas, r.View.CsvProtectFormulas);
        Assert.Equal(d.View.FontFamily, r.View.FontFamily);
        Assert.Equal(d.Monitoring.GoodLatencyMs, r.Monitoring.GoodLatencyMs);
        Assert.Equal(d.Background.Concurrency, r.Background.Concurrency);
        Assert.Equal(d.ConfirmationThreshold, r.ConfirmationThreshold);
        Assert.Equal(macCount, vm.MacMethods.Count); // lists reloaded, not appended
        Assert.Equal(BannerServices.All.Count, vm.BannerItems.Count);

        // not options: unchanged
        Assert.Equal("10.20.0.0/24", Assert.Single(r.Ranges).Target);
        Assert.Same(credential, Assert.Single(r.Credentials));
        Assert.Equal("Head office", Assert.Single(r.Tools.KmsProfiles).Name);
        Assert.Equal("RDP", Assert.Single(r.Applications.Applications).Name);
        Assert.True(r.View.DarkMode); // a View menu choice, not on the Options tabs
    }
}
