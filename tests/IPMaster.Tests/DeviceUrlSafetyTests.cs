using IPMaster.Infrastructure.Management;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (SEC-1): URLs a device reports (SSDP presentationURL, mDNS adminurl, WSD) open only as web pages.</summary>
public class DeviceUrlSafetyTests
{
    [Theory]
    [InlineData("http://10.0.0.5/")]
    [InlineData("https://camera.local:8443/admin")]
    public void Web_pages_are_accepted(string url) => Assert.True(Shell.IsDeviceWebUrl(url));

    [Theory]
    [InlineData(@"file://attacker/share/payload.exe")]
    [InlineData(@"file:///C:/Windows/System32/calc.exe")]
    [InlineData(@"\\attacker\share\payload.exe")]
    [InlineData("ms-settings:network")]
    [InlineData("ssh://10.0.0.5")]
    [InlineData("javascript:alert(1)")]
    [InlineData("")]
    public void Anything_else_is_refused_and_not_started(string url)
    {
        Assert.False(Shell.IsDeviceWebUrl(url));
        var result = Shell.OpenDeviceUrl(url); // refused before any process start
        Assert.False(result.Success);
    }

    [Theory]
    // SEC-2: ONVIF credentials go only to the camera that answered, never to a host its reply names
    [InlineData("http://10.0.0.5/onvif/device_service", "10.0.0.5", true)]
    [InlineData("https://10.0.0.5:8443/onvif/media", "10.0.0.5", true)]
    [InlineData("http://[fe80::1]/onvif/device_service", "fe80::1", true)]
    [InlineData("http://10.0.0.6/onvif/device_service", "10.0.0.5", false)]
    [InlineData("http://attacker.example/onvif", "10.0.0.5", false)]
    [InlineData("http://10.0.0.5/onvif/device_service", "::ffff:10.0.0.5", true)]
    public void Onvif_credentials_go_only_to_the_responder(string url, string responder, bool expected) =>
        Assert.Equal(expected, IPMaster.Infrastructure.Discovery.OnvifDiscovery.IsResponder(new Uri(url), System.Net.IPAddress.Parse(responder)));

    [Theory]
    // SEC-4: a share name comes from the target; explorer.exe and drive mapping must get one plain share path
    [InlineData("Public", true)]
    [InlineData("ADMIN$", true)]
    [InlineData("Team Files", true)]
    [InlineData(@"x\..\..\c$", false)]
    [InlineData("a,/select,C:\\Windows", false)]
    [InlineData("/e,x", false)]
    [InlineData("..", false)]
    [InlineData("", false)]
    [InlineData("bad\u0001name", false)]
    public void Share_names_are_checked_before_explorer_or_drive_mapping(string name, bool expected) =>
        Assert.Equal(expected, Shell.IsSafeShareName(name));
}
