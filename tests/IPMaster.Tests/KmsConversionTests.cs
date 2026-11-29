using System.Xml.Linq;
using IPMaster.Core.Tools;
using IPMaster.Desktop.Views;

namespace IPMaster.Tests;

/// <summary>D-123 License Conversion: synthetic products only; nothing touches the real licence.</summary>
public class KmsConversionTests
{
    private static KmsProduct Server(string edition, int build = 20348, string name = "Windows Server 2022 Standard Evaluation") => new()
    {
        Family = KmsFamily.WindowsServer, Name = name, Edition = edition, Build = build.ToString(System.Globalization.CultureInfo.InvariantCulture), IsServer = true,
        Channel = LicenseChannel.Retail, State = ActivationState.Grace, ProductId = Guid.NewGuid().ToString(),
    };

    private static KmsProduct Pro(LicenseChannel channel) => new()
    {
        Family = KmsFamily.Windows, Name = "Windows 11 Pro", Edition = "Professional", Build = "26100", Channel = channel, State = ActivationState.Licensed,
        ProductId = Guid.NewGuid().ToString(), PartialKey = "3V66T", Key = KmsCatalog.MatchWindows("Professional", 26100, false, "Windows 10 Pro"),
    };

    internal static IReadOnlyList<ConversionOption> SampleOptions() => KmsConversion.Options(
        [Pro(LicenseChannel.Retail), Server("ServerStandardEval")],
        new ClickToRunInfo(["ProPlus2024Retail", "VisioPro2024Retail", "HomeBusiness2024Retail"], "16.0.17932.20000", "x64"), isDomainController: false);

    [Fact]
    public void Retail_oem_and_mak_windows_convert_with_the_catalog_gvlk_and_kms_clients_do_not()
    {
        foreach (var channel in new[] { LicenseChannel.Retail, LicenseChannel.Oem, LicenseChannel.VolumeMak })
        {
            var o = Assert.Single(KmsConversion.Options([Pro(channel)], null, false));
            Assert.Equal(ConversionKind.InstallGvlk, o.Kind);
            Assert.Equal("W269N-WFGWX-YVC9B-4J6C9-T83GX", o.Key!.Key);
            Assert.Contains("replaces *****-3V66T", KmsConversion.Preview(o), StringComparison.Ordinal);
        }

        Assert.False(Assert.Single(KmsConversion.Options([Pro(LicenseChannel.VolumeKmsClient)], null, false)).IsPossible);
        Assert.False(Assert.Single(KmsConversion.Options([Pro(LicenseChannel.Subscription)], null, false)).IsPossible);
    }

    [Theory]
    [InlineData("ServerStandardEval", "ServerStandard", "VDYBN-27WPP-V4HQT-9VMD4-VMK7H")]
    [InlineData("ServerDatacenterEval", "ServerDatacenter", "WX4NM-KYWYW-QJJR4-XV3QB-6VM33")]
    public void Server_evaluation_converts_with_dism_to_the_same_edition(string edition, string target, string key)
    {
        var o = Assert.Single(KmsConversion.Options([Server(edition)], null, false));
        Assert.Equal(ConversionKind.ServerEvaluation, o.Kind);
        Assert.Equal(target, o.TargetEdition);
        Assert.True(o.RequiresRestart);
        Assert.Equal(["/Online", $"/Set-Edition:{target}", $"/ProductKey:{key}", "/AcceptEula"], KmsConversion.DismArguments(o.TargetEdition, o.Key!));
        Assert.Null(KmsConversion.ValidateEdition(target, key));
    }

    [Fact]
    public void Evaluation_conversion_is_refused_on_domain_controllers_old_builds_and_unknown_keys()
    {
        Assert.Contains("domain controller", Assert.Single(KmsConversion.Options([Server("ServerStandardEval")], null, true)).Reason, StringComparison.Ordinal);
        Assert.False(Assert.Single(KmsConversion.Options([Server("ServerStandardEval", 9600)], null, false)).IsPossible);
        Assert.False(Assert.Single(KmsConversion.Options([Server("ServerStandardEval", 17763, "Windows Server")], null, false)).IsPossible); // 1809 or 2019: ambiguous
        // the elevated run checks again: only the two targets, only that target's catalog key
        Assert.NotNull(KmsConversion.ValidateEdition("ServerStandard", "WX4NM-KYWYW-QJJR4-XV3QB-6VM33")); // Datacenter key
        Assert.NotNull(KmsConversion.ValidateEdition("ServerStandard", "AAAAA-BBBBB-CCCCC-DDDDD-EEEEE"));
        Assert.NotNull(KmsConversion.ValidateEdition("ServerStandard /Quiet", "VDYBN-27WPP-V4HQT-9VMD4-VMK7H"));
        Assert.NotNull(KmsConversion.ValidateEdition("Professional", "W269N-WFGWX-YVC9B-4J6C9-T83GX"));
    }

    [Fact]
    public void Office_retail_becomes_one_deployment_tool_run_with_volume_products_and_gvlks()
    {
        var options = KmsConversion.OfficeOptions(new ClickToRunInfo(["ProPlus2024Retail", "VisioPro2024Retail", "ProjectStd2021Retail", "HomeBusiness2024Retail", "O365ProPlusRetail"], "16.0", "x64"));
        var odt = Assert.Single(options, o => o.IsPossible);
        Assert.Equal(ConversionKind.OfficeDeploymentTool, odt.Kind);
        Assert.Contains(options, o => !o.IsPossible && o.Product == "HomeBusiness2024Retail"); // no volume edition: listed, not converted
        Assert.DoesNotContain(options, o => o.Product.Contains("O365", StringComparison.Ordinal)); // subscriptions are not retail licences

        var xml = XElement.Parse(KmsConversion.OfficeConfiguration(odt));
        var added = xml.Elements("Add").SelectMany(a => a.Elements("Product").Select(p => (Channel: (string)a.Attribute("Channel")!, Edition: (string)a.Attribute("OfficeClientEdition")!, Id: (string)p.Attribute("ID")!, Key: (string)p.Attribute("PIDKEY")!))).ToList();
        Assert.Contains(("PerpetualVL2024", "64", "ProPlus2024Volume", "XJ2XN-FW8RK-P4HMP-DKDBV-GCVGB"), added);
        Assert.Contains(("PerpetualVL2024", "64", "VisioPro2024Volume", "B7TN8-FJ8V3-7QYCP-HQPMV-YY89G"), added);
        Assert.Contains(("PerpetualVL2021", "64", "ProjectStd2021Volume", "J2JDC-NJCYY-9RGQ4-YXWMH-T3D4T"), added);
        Assert.Equal(["ProPlus2024Retail", "VisioPro2024Retail", "ProjectStd2021Retail"], xml.Element("Remove")!.Elements("Product").Select(p => (string)p.Attribute("ID")!));
        Assert.Equal("FALSE", (string)xml.Element("Remove")!.Attribute("All")!); // never removes other Office products
        Assert.All(added, a => Assert.True(KmsCatalog.IsCatalogKey(a.Key)));
    }

    [Fact]
    public void Verification_reads_the_licence_after_the_conversion()
    {
        var o = Assert.Single(KmsConversion.Options([Pro(LicenseChannel.Retail)], null, false));
        Assert.False(KmsConversion.Verified(o, [Pro(LicenseChannel.Retail)]));
        Assert.True(KmsConversion.Verified(o, [Pro(LicenseChannel.VolumeKmsClient)]));
        var eval = Assert.Single(KmsConversion.Options([Server("ServerStandardEval")], null, false));
        Assert.False(KmsConversion.Verified(eval, [Server("ServerStandardEval")]));
        Assert.True(KmsConversion.Verified(eval, [Server("ServerStandard")]));
    }

    [Fact]
    public Task Dialog_previews_and_needs_the_entitlement_confirmation() => HeadlessUi.RunAsync(() =>
    {
        var w = new KmsConversionWindow(SampleOptions(), supported: true);
        w.Show();
        try
        {
            Assert.True(KmsConversion.Options([Pro(LicenseChannel.Retail)], null, false)[0].IsPossible);
            Assert.False(w.ConvertButton.IsEnabled); // not before the confirmation
            w.Entitled.IsChecked = true;
            Assert.True(w.ConvertButton.IsEnabled);
            w.List.SelectedIndex = w.List.ItemCount - 1; // the Home & Business entry: not convertible
            Assert.False(w.ConvertButton.IsEnabled);
            Assert.False(w.Entitled.IsChecked); // confirmed per conversion
            w.List.SelectedIndex = 1;
            Assert.Contains("DISM /Online /Set-Edition:ServerStandard", w.PreviewText, StringComparison.Ordinal);
        }
        finally
        {
            w.Close();
        }

        return Task.CompletedTask;
    });
}
