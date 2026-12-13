using System.Text.Json;
using System.Xml.Linq;
using IPMaster.Core.Results;
using IPMaster.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace IPMaster.Tests;

/// <summary>
/// D-129 / IPM-DATA-011: grid captions changed (sentence case, "Hostname", "TLS subject"), export names did not. These are the
/// export names of every built-in column in catalog order as released in 0.10.0; a change here breaks scripts that read
/// IPMaster exports and needs a migration, not a silent edit.
/// </summary>
public class ExportSchemaTests
{
    private static readonly string[] Released =
    [
        "IP Address", "Status", "Response Time", "Host Name", "MAC Address", "NIC Vendor", "Device Type", "Ping Method", "TTL", "Packet Loss",
        "Jitter", "NetBIOS Name", "Workgroup/Domain", "Windows Version", "IPv6 Address", "Open TCP Ports", "UDP Ports", "Services",
        "RTSP Streams", "SSL Subject", "SSL Issuer", "SSL Expiry", "User Accounts", "Logged-on Users", "Logged-on SIDs", "Remote Time",
        "Installed Applications", "Monitor", "Terminal Sessions", "Shares", "Location", "Last Scanned", "Last Seen",
    ];

    [Fact]
    public void Export_names_of_the_built_in_columns_are_the_released_ones_in_order() =>
        Assert.Equal(Released, ColumnCatalog.All.Select(c => c.Header));

    [Fact]
    public void Grid_captions_are_sentence_case_and_use_the_correct_terms()
    {
        Assert.Equal("IP address", ColumnCatalog.IpAddress.DisplayHeader);
        Assert.Equal("Hostname", ColumnCatalog.HostName.DisplayHeader);
        Assert.Equal("MAC address", ColumnCatalog.MacAddress.DisplayHeader);
        Assert.Equal("Response time", ColumnCatalog.ResponseTime.DisplayHeader);
        Assert.Equal("Last seen", ColumnCatalog.LastSeen.DisplayHeader);
        Assert.Equal("TLS subject", ColumnCatalog.TlsSubject.DisplayHeader); // the value is a TLS certificate's subject
        Assert.All(ColumnCatalog.All, c => Assert.DoesNotMatch(@" [A-Z][a-z]", c.DisplayHeader.Replace("NetBIOS", "", StringComparison.Ordinal)));
        // a user-defined column shows exactly what the user typed
        var user = new ResultColumn("q:1", "My Custom Query", ColumnKind.Text, (_, _) => "");
        Assert.Equal("My Custom Query", user.DisplayHeader);
    }

    [Fact]
    public void Columns_are_found_by_export_name_display_name_or_id()
    {
        foreach (var name in new[] { "Host Name", "hostname", "hostName" })
        {
            var (cols, unknown) = ColumnCatalog.Select([name]);
            Assert.Same(ColumnCatalog.HostName, Assert.Single(cols));
            Assert.Empty(unknown);
        }
    }

    [Fact]
    public async Task Every_export_format_writes_the_released_names()
    {
        var devices = new[] { RichSamples.Full(), Samples.Device("10.0.0.9") };
        var columns = ColumnCatalog.All;

        var csv = new StringWriter();
        CsvExporter.Write(csv, columns, devices, new CsvOptions());
        Assert.StartsWith(string.Join(',', Released.Select(h => CsvExporter.Escape(h, ',', false))) + "\r\n", csv.ToString(), StringComparison.Ordinal);

        var txt = TextExporter.Render(columns, devices, ColumnFormat.Default, splitMultiValues: false);
        Assert.All(Released, h => Assert.Contains(h, txt.Split('\n')[0], StringComparison.Ordinal));

        var html = HtmlExporter.Render(columns, devices, ColumnFormat.Default, new ScanMetadata());
        Assert.Equal(Released, System.Text.RegularExpressions.Regex.Matches(html, "<th>([^<]*)</th>").Select(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value)));

        using var json = new MemoryStream();
        JsonExporter.Write(json, columns, devices, new ScanMetadata());
        using var doc = JsonDocument.Parse(json.ToArray());
        Assert.Equal(Released, doc.RootElement.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("header").GetString()));

        var dir = Directory.CreateTempSubdirectory("ipm-schema-").FullName;
        var xmlPath = Path.Combine(dir, "r.xml");
        await ResultsXml.ExportAsync(xmlPath, columns, devices, new ScanMetadata());
        var xml = XDocument.Load(xmlPath);
        Assert.Equal(Released, xml.Descendants().Where(e => e.Name.LocalName == "column").Select(e => (string)e.Attribute("header")!));

        var dbPath = Path.Combine(dir, "r.db");
        await SqliteExporter.ExportAsync(dbPath, columns, devices, ColumnFormat.Default);
        await using (var db = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await db.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT name FROM pragma_table_info('DEVICE') WHERE name <> 'id' ORDER BY cid";
            var names = new List<string>();
            await using (var r = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken))
            {
                while (await r.ReadAsync(TestContext.Current.CancellationToken)) names.Add(r.GetString(0));
            }

            Assert.Equal(Released, names);
        }

        Directory.Delete(dir, recursive: true);
    }
}
