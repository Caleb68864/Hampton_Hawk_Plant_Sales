using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using HamptonHawksPlantSales.Api.Configuration;
using Microsoft.Extensions.Configuration;

namespace HamptonHawksPlantSales.Tests.Auth;

/// <summary>
/// The shipped <c>docker-compose.yml</c> must name the <c>web</c> container as the API's
/// one trusted proxy. Without it every station behind the web container's nginx shares
/// a single address, so one station's mistyped PINs lock the whole venue out of PIN
/// actions. The API accepts only IP addresses (a container name would stop it at
/// startup), so the compose file pins <c>web</c> to a fixed address on a fixed subnet.
/// These tests read the real file, so editing one of the three values alone fails here.
/// </summary>
public class ComposeTrustedProxyTests
{
    private static string ComposeText()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "docker-compose.yml")))
            dir = dir.Parent;
        dir.Should().NotBeNull("docker-compose.yml sits at the repository root");
        return File.ReadAllText(Path.Combine(dir!.FullName, "docker-compose.yml"));
    }

    private static string Default()
    {
        var m = Regex.Match(ComposeText(), @"ForwardedHeaders__KnownProxies:\s*""\$\{ForwardedHeaders__KnownProxies:-([^}]*)\}""");
        m.Success.Should().BeTrue("the api service sets ForwardedHeaders__KnownProxies with a default");
        return m.Groups[1].Value;
    }

    [Fact]
    public void Api_TrustsExactlyOneProxy_ByIpAddress()
    {
        var value = Default();
        IPAddress.TryParse(value, out _).Should().BeTrue("the API rejects anything but an IP address, and a container name would stop it at startup");

        var options = TrustedProxies.Resolve(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [TrustedProxies.KnownProxiesKey] = value })
            .Build());

        options.Should().NotBeNull();
        options!.KnownProxies.Should().ContainSingle().Which.ToString().Should().Be(value);
        options.KnownNetworks.Should().BeEmpty("a whole range would also trust anything else that lives in it");
    }

    [Fact]
    public void TrustedProxy_IsTheWebContainersFixedAddress_OnTheDeclaredSubnet()
    {
        var text = ComposeText();
        var trusted = IPAddress.Parse(Default());

        var web = Regex.Match(text, @"(?ms)^  web:.*?^\S");
        var webBlock = web.Success ? web.Value : text[text.IndexOf("  web:", StringComparison.Ordinal)..];
        var ip = Regex.Match(webBlock, @"ipv4_address:\s*([0-9.]+)");
        ip.Success.Should().BeTrue("web must have a fixed address for the API to name");
        IPAddress.Parse(ip.Groups[1].Value).Should().Be(trusted);

        var subnet = Regex.Match(text, @"subnet:\s*([0-9.]+)/(\d+)");
        subnet.Success.Should().BeTrue("a fixed address needs a declared subnet");
        var prefix = int.Parse(subnet.Groups[2].Value);
        var net = IPAddress.Parse(subnet.Groups[1].Value).GetAddressBytes();
        var addr = trusted.GetAddressBytes();
        var bits = BitConverter.ToUInt32(net.Reverse().ToArray()) ^ BitConverter.ToUInt32(addr.Reverse().ToArray());
        (bits >> (32 - prefix)).Should().Be(0u, "the trusted address must lie inside the declared subnet");

        // The bridge gateway is .1 of the subnet: a phone reaching the published :8080
        // arrives from there, so it must never be the trusted proxy.
        addr[3].Should().NotBe(1);
    }
}
