using FluentAssertions;
using Harbora.Application.Abstractions;
using Harbora.Domain.Mail;
using Harbora.Infrastructure.Mail;
using Xunit;

namespace Harbora.Tests.Mail;

public sealed class MailServerChecksTests
{
    private static readonly MailServer Server = new() { PublicHostname = "mail.example.com" };

    [Fact]
    public async Task A_well_set_up_server_passes_every_line()
    {
        var dns = new ScriptedMailDns();
        dns.Addresses["mail.example.com"] = ["203.0.113.25"];
        var reverse = new ReverseDns(dns) { ["203.0.113.25"] = ["mail.example.com."] };

        var lines = await new MailServerChecks(reverse, new Ports()).RunAsync(Server, isLocal: false, default);

        lines.Should().OnlyContain(l => l.Ok == true);
        lines.Select(l => l.Name).Should().Equal(
            "A/AAAA", "PTR 203.0.113.25", "TCP 25", "TCP 465", "TCP 587", "TCP 993", "TCP 443", "Outbound 25");
        lines.Last().Detail.Should().Contain("panel's host", "a remote server's outbound 25 is not what was tested");
    }

    [Fact]
    public async Task A_wrong_reverse_name_a_closed_port_and_blocked_outbound_25_are_each_named()
    {
        var dns = new ScriptedMailDns();
        dns.Addresses["mail.example.com"] = ["203.0.113.25"];
        var reverse = new ReverseDns(dns) { ["203.0.113.25"] = ["vps-1234.provider.net"] };
        var ports = new Ports { Closed = { ("mail.example.com", 465), (MailServerChecks.OutboundProbeHost, 25) } };

        var lines = await new MailServerChecks(reverse, ports).RunAsync(Server, isLocal: true, default);

        lines.Single(l => l.Name == "PTR 203.0.113.25").Ok.Should().BeFalse();
        lines.Single(l => l.Name == "PTR 203.0.113.25").Detail.Should().Contain("vps-1234.provider.net");
        lines.Single(l => l.Name == "TCP 465").Ok.Should().BeFalse();
        lines.Single(l => l.Name == "TCP 25").Detail.Should().Contain("firewall in front of it is not seen");
        lines.Single(l => l.Name == "Outbound 25").Ok.Should().BeFalse();
        lines.Should().OnlyContain(l => !string.IsNullOrWhiteSpace(l.DetailFa));
    }

    [Fact]
    public async Task A_name_with_no_address_skips_the_port_lines_instead_of_failing_them()
    {
        var lines = await new MailServerChecks(new ScriptedMailDns(), new Ports()).RunAsync(Server, isLocal: false, default);

        lines.First().Ok.Should().BeFalse();
        lines.Where(l => l.Name.StartsWith("TCP ")).Should().OnlyContain(l => l.Ok == null);
    }

    [Fact]
    public async Task A_lookup_that_does_not_answer_is_not_reported_as_missing()
    {
        var dns = new ScriptedMailDns { Failing = true };

        var lines = await new MailServerChecks(dns, new Ports()).RunAsync(Server, isLocal: false, default);

        lines.First().Ok.Should().BeNull();
    }

    private sealed class Ports : IMailPortProbe
    {
        public HashSet<(string Host, int Port)> Closed { get; } = [];
        public Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(!Closed.Contains((host, port)));
    }

    private sealed class ReverseDns(ScriptedMailDns inner) : Dictionary<string, string[]>, IMailDnsLookup
    {
        public Task<DnsAnswer<string>> TxtAsync(string name, CancellationToken ct) => inner.TxtAsync(name, ct);
        public Task<DnsAnswer<DnsMxRecord>> MxAsync(string name, CancellationToken ct) => inner.MxAsync(name, ct);
        public Task<DnsAnswer<string>> AddressesAsync(string host, CancellationToken ct) => inner.AddressesAsync(host, ct);
        public Task<DnsAnswer<string>> ReverseAsync(string address, CancellationToken ct) =>
            Task.FromResult(TryGetValue(address, out var names) ? DnsAnswer<string>.Of(names) : DnsAnswer<string>.None);
    }
}
