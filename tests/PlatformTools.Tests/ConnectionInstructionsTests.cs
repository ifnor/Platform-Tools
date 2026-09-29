using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.Tests;

public sealed class ConnectionInstructionsTests
{
    private static ShareProfile Profile(string protocol) => new(1, "service", protocol, "service.example.com", 2200, true);

    [Fact]
    public void SshKeys_AreStableAcrossLocalPorts_AndSeparateAcrossHosts()
    {
        var first = ConnectionInstructions.Build(Profile("ssh"), 2222, "alice", null, true);
        var second = ConnectionInstructions.Build(Profile("ssh"), 2223, "alice", null, true);
        var other = ConnectionInstructions.Build(Profile("ssh") with { Hostname = "other.example.com" }, 2222, "alice", null, true);
        Assert.Equal(first.Replace("2222", "2223"), second);
        Assert.NotEqual(first, other);
        Assert.Contains("-l alice 127.0.0.1", first);
        Assert.DoesNotContain("StrictHostKeyChecking=no", first);
    }
    [Theory]
    [InlineData("a;whoami")] [InlineData("$(whoami)")] [InlineData("-oProxyCommand=x")] [InlineData("a b")]
    public void UnsafeSshUsername_IsRejected(string user) => Assert.Throws<ArgumentException>(() => ConnectionInstructions.Build(Profile("ssh"), 2222, user, null, true));

    [Fact]
    public void SmbPaths_ArePlatformAware()
    {
        Assert.Equal(@"\\127.0.0.1\Shared Files", ConnectionInstructions.Build(Profile("smb"), 445, null, "Shared Files", true));
        Assert.Equal("smb://127.0.0.1:8445/Shared%20Files", ConnectionInstructions.Build(Profile("smb"), 8445, null, "Shared Files", false));
        Assert.DoesNotContain(@"\\127.0.0.1", ConnectionInstructions.Build(Profile("smb"), 8445, null, "Shared Files", true));
    }

    [Theory]
    [InlineData("../secret")] [InlineData("a\\b")] [InlineData("x\ny")]
    public void InvalidShareName_IsRejected(string share) => Assert.Throws<ArgumentException>(() => ConnectionInstructions.Build(Profile("smb"), 445, null, share, true));

    [Theory]
    [InlineData("mysql", "mysql --protocol=TCP")]
    [InlineData("postgresql", "psql")]
    [InlineData("redis", "redis-cli")]
    [InlineData("sqlserver", "sqlcmd")]
    public void DatabasePreset_UsesActualPort(string preset, string expected)
    {
        var result = ConnectionInstructions.Build(Profile("tcp") with { ClientPreset = preset }, 45678, null, null, true);
        Assert.StartsWith(expected, result); Assert.Contains("45678", result); Assert.Contains("127.0.0.1", result);
    }

    [Theory]
    [InlineData("ssh", "tcp")] [InlineData("rdp", "rdp")] [InlineData("smb", "tcp")] [InlineData("tcp", "tcp")]
    public void ProcessArguments_UseSameLoopbackAndProtocol(string protocol, string command)
    {
        var info = ClientProxyProcess.CreateStartInfo(Profile(protocol), 45678);
        Assert.Equal(new[] { "access", command, "--hostname", "service.example.com", "--url", "127.0.0.1:45678" }, info.ArgumentList);
        Assert.False(info.UseShellExecute);
    }
}
