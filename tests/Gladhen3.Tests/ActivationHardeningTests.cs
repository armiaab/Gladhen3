using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Gladhen3.Services;
using Xunit;

namespace Gladhen3.Tests;

/// <summary>
/// What a web page or another process can push into the app: a gladhen2: link, or a message on
/// the activation pipe. Network paths must never reach File.Exists, and the pipe must stay this
/// user's.
/// </summary>
public sealed class ActivationHardeningTests
{
    private static string OpenUri(params string[] paths)
        => "gladhen2:///open?files=" + string.Join(",", paths.Select(Uri.EscapeDataString));

    [Theory]
    [InlineData(@"\\attacker\share\a.jpg")]
    [InlineData(@"//attacker/share/a.jpg")]
    [InlineData(@"\\attacker@SSL\DavWWWRoot\a.jpg")]
    [InlineData(@"\\?\UNC\attacker\share\a.jpg")]
    [InlineData(@"\\?\C:\a.jpg")]
    [InlineData(@"\\.\pipe\something")]
    [InlineData(@"\??\C:\a.jpg")]
    [InlineData(@"a.jpg")]
    [InlineData(@"C:a.jpg")]
    [InlineData(@"\a.jpg")]
    [InlineData("C:\\a\0.jpg")]
    public void UriDropsPathsThatAreNotOnALocalDrive(string path)
    {
        Assert.Empty(ActivationProtocol.ParseUri(OpenUri(path)));
    }

    [Fact]
    public void UriKeepsLocalPathsBesideRejectedOnes()
    {
        var parsed = ActivationProtocol.ParseUri(OpenUri(@"C:\Scans\a.pdf", @"\\attacker\share\b.jpg", @"Z:\mapped\c.png"));

        Assert.Equal([@"C:\Scans\a.pdf", @"Z:\mapped\c.png"], parsed);
    }

    [Fact]
    public void UriPathsAreNormalised()
    {
        var parsed = ActivationProtocol.ParseUri(OpenUri("C:/Scans/old/../a.pdf"));

        Assert.Equal([@"C:\Scans\a.pdf"], parsed);
    }

    [Theory]
    [InlineData("http:///open?files=C%3A%5Ca.pdf")]
    [InlineData("file:///open?files=C%3A%5Ca.pdf")]
    [InlineData("gladhen2://attacker/open?files=C%3A%5Ca.pdf")]
    [InlineData("gladhen2:///other?files=C%3A%5Ca.pdf")]
    [InlineData("gladhen2:///open/more?files=C%3A%5Ca.pdf")]
    public void UriOtherThanOpenIsIgnored(string uri)
    {
        Assert.Empty(ActivationProtocol.ParseUri(uri));
    }

    [Fact]
    public void UriSchemeIsCaseInsensitive()
    {
        Assert.Equal([@"C:\a.pdf"], ActivationProtocol.ParseUri("GLADHEN2:///open?files=C%3A%5Ca.pdf"));
    }

    [Fact]
    public void PipeNameIsPerUser()
    {
        using var identity = WindowsIdentity.GetCurrent();

        Assert.Contains(identity.User!.Value, ActivationProtocol.PipeName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PipeCarriesAMessageBetweenServerAndClient()
    {
        var name = UniquePipeName();
        string[] paths = [@"C:\Scans\a.pdf", @"D:\b.jpg"];

        await using var server = ActivationProtocol.CreateServer(name);
        var connected = server.WaitForConnectionAsync();

        using var client = ActivationProtocol.CreateClient(name);
        await client.ConnectAsync(2000);
        await connected;

        // Reading first, as the app does: Write flushes, and a pipe flush waits for the reader.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var reading = ActivationProtocol.ReadAsync(server, timeout.Token);
        await Task.Run(() => ActivationProtocol.Write(client, paths));

        Assert.Equal(paths, await reading);
    }

    [Fact]
    public void PipeAllowsOnlyThisUserAndDeniesTheNetwork()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

        using var server = ActivationProtocol.CreateServer(UniquePipeName());
        var rules = server.GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        var allowed = rules.Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => r.IdentityReference).Distinct().ToList();
        var allowedSids = new[] { identity.User, identity.Owner }.Distinct().ToList();
        Assert.All(allowed, sid => Assert.Contains(sid, allowedSids));
        Assert.Contains(identity.User, allowed);

        Assert.Contains(rules, r =>
            r.AccessControlType == AccessControlType.Deny &&
            r.IdentityReference.Equals(network) &&
            r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
    }

    /// <summary>The listener serves one connection at a time, so nobody else gets a second instance.</summary>
    [Fact]
    public void PipeHasASingleInstance()
    {
        var name = UniquePipeName();
        using var server = ActivationProtocol.CreateServer(name);

        Assert.Throws<IOException>(() => ActivationProtocol.CreateServer(name).Dispose());
    }

    [Fact]
    public async Task SilentSenderTimesOut()
    {
        var name = UniquePipeName();

        await using var server = ActivationProtocol.CreateServer(name);
        var connected = server.WaitForConnectionAsync();
        using var client = ActivationProtocol.CreateClient(name);
        await client.ConnectAsync(2000);
        await connected;

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ActivationProtocol.ReadAsync(server, timeout.Token));
    }

    private static string UniquePipeName() => "Gladhen3_Test_" + Guid.NewGuid().ToString("N");
}
