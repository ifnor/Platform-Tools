using System.Net;
using System.Net.Sockets;
using System.Text;
using PlatformTools.App.Services;
using PlatformTools.App.Models;

namespace PlatformTools.Tests;

public sealed class OriginProbeTests
{
    [Fact]
    public async Task Probe_ReportsTcpReachabilityWithoutClaimingAuthentication()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        try
        {
            var message = await OriginProbe.CheckAsync($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", "tcp");
            Assert.Contains("TCP", message);
            Assert.True(message.Contains("业务认证") || message.Contains("authentication"));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task FileImport_RejectsOversizedContent()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 20000)));
        await Assert.ThrowsAsync<FormatException>(() => ShareProfile.ReadFileContentAsync(stream));
    }
}
