using PlatformTools.App.Models;

namespace PlatformTools.Tests;

public sealed class ShareProfileTests
{
    [Theory]
    [InlineData("http", "http://web.example.com")]
    [InlineData("https", "https://web.example.com")]
    [InlineData("ssh", "ssh.example.com")]
    [InlineData("rdp", "rdp.example.com")]
    [InlineData("smb", "smb.example.com")]
    [InlineData("tcp", "tcp.example.com")]
    public void SupportedProfiles_RoundTrip(string protocol, string hostname)
    {
        var profile = new ShareProfile(1, "demo", protocol, hostname, 12345, true);
        Assert.Equal(profile, ShareProfile.Parse(profile.ToShareCode()));
    }

    [Fact]
    public void ImportedUnknownCredentialFields_AreNotExported()
    {
        var profile = ShareProfile.Parse("""{"Version":1,"Name":"demo","Protocol":"tcp","Hostname":"db.example.com","SuggestedLocalPort":3306,"RequiresAccess":true,"Password":"password-secret","ApiToken":"token-secret","TunnelSecret":"tunnel-secret"}""");
        var serialized = System.Text.Json.JsonSerializer.Serialize(profile);
        Assert.DoesNotContain("secret", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Password", serialized);
    }

    [Fact]
    public void OptionalPreset_RoundTrips_AndOldPayloadsStillLoad()
    {
        var profile = new ShareProfile(1, "db", "tcp", "db.example.com", 15432, true) { ClientPreset = "postgresql" };
        Assert.Equal(profile, ShareProfile.Parse(profile.ToShareCode()));
        Assert.Null(ShareProfile.Parse(new ShareProfile(1, "old", "tcp", "db.example.com", 3306, false).ToShareCode()).ClientPreset);
    }

    [Theory]
    [InlineData("ssh", "127.0.0.1", null)]
    [InlineData("ssh", "example.com:22", null)]
    [InlineData("tcp", "db.example.com", "unknown")]
    [InlineData("ssh", "ssh.example.com", "mysql")]
    [InlineData("http", "http://user:password@example.com", null)]
    public void UnsafeHostOrPreset_IsRejected(string protocol, string host, string? preset)
    {
        var profile = new ShareProfile(1, "test", protocol, host, 1234, false) { ClientPreset = preset };
        Assert.Throws<FormatException>(() => ShareProfile.Parse(profile.ToShareCode()));
    }

    [Fact]
    public void OversizedInput_IsRejectedBeforeDecoding() => Assert.Throws<FormatException>(() => ShareProfile.Parse(new string('a', ShareProfile.MaxInputLength + 1)));

    [Fact]
    public void ShareCode_RoundTripsAllConnectionFields()
    {
        var expected = new ShareProfile(1, "office-ssh", "ssh", "ssh.example.com", 2222, true);
        var actual = ShareProfile.Parse(expected.ToShareCode());
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void JsonFile_IsAcceptedAsPtLinkPayload()
    {
        const string json = """{"Version":1,"Name":"demo","Protocol":"rdp","Hostname":"rdp.example.com","SuggestedLocalPort":3390,"RequiresAccess":true}""";
        var profile = ShareProfile.Parse(json);
        Assert.Equal("rdp", profile.Protocol);
        Assert.Equal(3390, profile.SuggestedLocalPort);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-share-code")]
    public void InvalidPayload_IsRejected(string payload) => Assert.ThrowsAny<Exception>(() => ShareProfile.Parse(payload));

    [Fact]
    public void UnsupportedProtocol_IsRejected()
    {
        const string json = """{"Version":1,"Name":"bad","Protocol":"file","Hostname":"file:///etc/passwd","SuggestedLocalPort":80,"RequiresAccess":false}""";
        Assert.Throws<FormatException>(() => ShareProfile.Parse(json));
    }

    [Fact]
    public void RemoteControlProfile_RoundTrips_AndRejectsInvalidSignalingOrCode()
    {
        var remote = ShareProfile.CreateRemote("MyPC", "wss://demo.trycloudflare.com/ws", "A1B2C3D4");
        var parsed = ShareProfile.Parse(remote.ToShareCode());
        Assert.True(parsed.IsRemoteControl);
        Assert.Equal("wss://demo.trycloudflare.com/ws", parsed.Hostname);
        Assert.Equal("A1B2C3D4", parsed.PairingCode);

        Assert.Throws<FormatException>(() => ShareProfile.Parse(ShareProfile.CreateRemote("MyPC", "https://not-ws.example.com", "A1B2C3D4").ToShareCode()));
        Assert.Throws<FormatException>(() => ShareProfile.Parse(ShareProfile.CreateRemote("MyPC", "wss://demo.trycloudflare.com/ws", "bad code!").ToShareCode()));
    }

    [Fact]
    public void BinaryPtlink_UnencryptedAndEncrypted_RoundTripAndRejectTampering()
    {
        var profile = ShareProfile.CreateRemote("OfficePC", "wss://signal.example.com/ws", "Z9Y8X7W6");

        // 1. Unencrypted binary .ptlink
        var raw = profile.ToBinaryPtlink();
        Assert.True(ShareProfile.IsBinaryPtlink(raw));
        Assert.False(ShareProfile.RequiresPassword(raw));
        Assert.Equal(profile, ShareProfile.ParseBytes(raw));

        // Tampering any byte must fail SHA-256 integrity verification.
        var tampered = (byte[])raw.Clone();
        tampered[10] ^= 0xFF;
        Assert.Throws<FormatException>(() => ShareProfile.ParseBytes(tampered));

        // 2. Password-encrypted binary .ptlink (AES-256-GCM)
        var encrypted = profile.ToBinaryPtlink("passphrase-123");
        Assert.True(ShareProfile.IsBinaryPtlink(encrypted));
        Assert.True(ShareProfile.RequiresPassword(encrypted));
        Assert.DoesNotContain("signal.example.com", System.Text.Encoding.UTF8.GetString(encrypted));
        Assert.Throws<ShareProfilePasswordRequiredException>(() => ShareProfile.ParseBytes(encrypted));
        Assert.Throws<FormatException>(() => ShareProfile.ParseBytes(encrypted, "wrong-password"));
        Assert.Equal(profile, ShareProfile.ParseBytes(encrypted, "passphrase-123"));

        // 3. Legacy text .ptlink still parses via ParseBytes
        var legacyBytes = System.Text.Encoding.UTF8.GetBytes(profile.ToShareCode());
        Assert.False(ShareProfile.IsBinaryPtlink(legacyBytes));
        Assert.Equal(profile, ShareProfile.ParseBytes(legacyBytes));
    }

    [Fact]
    public void InvalidPort_IsRejected()
    {
        const string json = """{"Version":1,"Name":"bad","Protocol":"tcp","Hostname":"db.example.com","SuggestedLocalPort":70000,"RequiresAccess":false}""";
        Assert.Throws<FormatException>(() => ShareProfile.Parse(json));
    }
}
