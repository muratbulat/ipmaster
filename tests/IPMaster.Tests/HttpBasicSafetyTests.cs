using IPMaster.Core.Security;
using IPMaster.Infrastructure.Queries;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (SEC-3): with certificate checks off, HTTPS is no safer than HTTP for Basic credentials.</summary>
public class HttpBasicSafetyTests
{
    private static readonly ResolvedCredential Basic = new("admin", "pw");

    [Fact]
    public async Task Basic_is_not_sent_to_a_name_when_certificates_are_not_checked()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HttpQueryProvider.FetchAsync(new Uri("https://device.invalid/redfish/v1"), Basic, acceptInvalidCertificates: true, TestContext.Current.CancellationToken));
        Assert.Contains("certificate", ex.Message, StringComparison.Ordinal);
    }

    private sealed class EndlessStream : Stream
    {
        public long Served;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Served; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'y', offset, count);
            Served += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Ssh_output_is_read_only_up_to_the_cap()
    {
        // RT-7: `yes` on the target used to be buffered whole before the cut
        var endless = new EndlessStream();
        var (text, truncated) = await SshQueryProvider.ReadCappedAsync(endless, 1000, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(truncated);
        Assert.Equal(1000, text.Length);
        Assert.True(endless.Served < 64 * 1024, $"read {endless.Served} bytes for a 1000-character cap");

        var (small, cut) = await SshQueryProvider.ReadCappedAsync(new MemoryStream("ok\n"u8.ToArray()), 1000, TestContext.Current.CancellationToken);
        Assert.Equal(("ok\n", false), (small, cut));
    }

    [Fact]
    public async Task Basic_over_plain_http_to_a_name_is_still_refused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HttpQueryProvider.FetchAsync(new Uri("http://device.invalid/"), Basic, acceptInvalidCertificates: false, TestContext.Current.CancellationToken));
    }
}
