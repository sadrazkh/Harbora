using FluentAssertions;
using Harbora.Application.Abstractions;
using Harbora.Data;
using Harbora.Domain.Mail;
using Harbora.Domain.Servers;
using Harbora.Infrastructure.Billing;
using Harbora.Infrastructure.Common;
using Harbora.Infrastructure.Deployments;
using Harbora.Infrastructure.Mail;
using Harbora.Infrastructure.Proxy;
using Harbora.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Harbora.Tests.Mail;

public sealed class ExternalMailProviderTests
{
    [Fact]
    public async Task Managed_provisioning_on_a_remote_server_publishes_https_and_mail_ports_itself()
    {
        await using var db = Database();
        var host = new Server { Name = "mail-node", Hostname = "203.0.113.10", IsLocal = false };
        db.Servers.Add(host);
        await db.SaveChangesAsync();
        var docker = new FakeDockerEngine();
        using var dir = new TempDir();
        var service = Service(db, docker, dir.File("mail.yml"));

        var result = await service.ProvisionAsync(
            host.Id, "mail.example.com", "http://203.0.113.10:8080",
            "stalwartlabs/stalwart:v0.16", "admin", "secret", 100, 200, 5, 25, default);

        result.Ok.Should().BeTrue(result.Error);
        var run = docker.RunRequests.Should().ContainSingle().Subject;
        run.Env["STALWART_PUBLIC_URL"].Should().Be("https://mail.example.com");
        run.PublishToHostPort.Should().Be(8080);
        run.AdditionalPublishedPorts.Should().Equal(new Dictionary<int, int>
        {
            [25] = 25, [443] = 443, [465] = 465, [587] = 587, [993] = 993
        });
        File.Exists(dir.File("mail.yml")).Should().BeFalse("a remote server has no Traefik in front of it");
    }

    [Fact]
    public async Task Managed_provisioning_beside_traefik_leaves_443_to_the_proxy_and_routes_the_mail_host_through()
    {
        await using var db = Database();
        var host = new Server { Name = "panel", Hostname = "203.0.113.10", IsLocal = true };
        db.Servers.Add(host);
        await db.SaveChangesAsync();
        var docker = new FakeDockerEngine();
        using var dir = new TempDir();
        var service = Service(db, docker, dir.File("mail.yml"));

        var result = await service.ProvisionAsync(
            host.Id, "Mail.Example.com.", "", "stalwartlabs/stalwart:v0.16", "admin", "secret", 100, 200, 5, 25, default);

        result.Ok.Should().BeTrue(result.Error);
        var run = docker.RunRequests.Should().ContainSingle().Subject;
        run.AdditionalPublishedPorts.Should().Equal(new Dictionary<int, int>
        {
            [25] = 25, [465] = 465, [587] = 587, [993] = 993
        });
        run.PublishToHostPort.Should().Be(8080, "Stalwart's setup wizard must be reached directly");
        var server = await db.MailServers.SingleAsync();
        server.PublicHostname.Should().Be("mail.example.com");
        server.ApiBaseUrl.Should().Be(MailIngress.LocalManagementUrl);
        server.LastError.Should().BeNull();
        docker.ConnectedNetworks("harbora-traefik").Should().Contain(MailIngress.Network);
        docker.ConnectedNetworks("harbora-panel").Should().Contain(MailIngress.Network);
        var route = await File.ReadAllTextAsync(dir.File("mail.yml"));
        route.Should().Contain("HostSNI(`mail.example.com`)").And.Contain("passthrough: true")
            .And.Contain("address: \"harbora-mail:443\"");
    }

    [Fact]
    public void After_setup_a_local_server_managed_over_the_mail_network_publishes_no_management_port()
    {
        var server = new MailServer { PublicHostname = "mail.example.com", ApiBaseUrl = MailIngress.LocalManagementUrl };

        MailPlatformService.ContainerRequest(server, recoveryAdmin: "admin:x", isLocal: true)
            .PublishToHostPort.Should().Be(8080, "the setup wizard is still running");
        MailPlatformService.ContainerRequest(server, recoveryAdmin: null, isLocal: true)
            .PublishToHostPort.Should().BeNull();
        var throughHost = new MailServer { PublicHostname = "mail.example.com", ApiBaseUrl = "http://203.0.113.10:8080" };
        MailPlatformService.ContainerRequest(throughHost, recoveryAdmin: null, isLocal: true)
            .PublishToHostPort.Should().Be(8080, "the panel was told to reach Stalwart through the host");
    }

    [Fact]
    public async Task A_mail_hostname_the_platform_already_serves_is_refused()
    {
        await using var db = Database();
        var host = new Server { Name = "panel", Hostname = "203.0.113.10" };
        db.Servers.Add(host);
        await db.SaveChangesAsync();
        var docker = new FakeDockerEngine();

        var result = await Service(db, docker, panelDomain: "panel.example.com").ProvisionAsync(
            host.Id, "panel.example.com", "", "stalwartlabs/stalwart:v0.16", "admin", "secret", 100, 200, 5, 25, default);

        result.Ok.Should().BeFalse();
        result.ErrorFa.Should().NotBeNullOrWhiteSpace();
        docker.RunRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_an_active_local_mail_server_the_route_file_is_removed()
    {
        await using var db = Database();
        using var dir = new TempDir();
        var path = dir.File("mail.yml");
        await File.WriteAllTextAsync(path, "tcp: {}");

        var problem = await Ingress(new FakeDockerEngine(), path).SyncAsync(db, default);

        problem.Should().BeNull();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task External_domain_persists_provider_dns_and_client_settings_without_billing()
    {
        await using var db = Database();
        var workspaceId = Guid.NewGuid();
        var service = Service(db);

        var result = await service.CreateExternalDomainAsync(
            workspaceId, "Example.COM", "Zoho", "mx.zoho.com", 10,
            "v=spf1 include:zoho.com -all", "zmail._domainkey", "v=DKIM1; p=abc",
            "v=DMARC1; p=quarantine", "imap.zoho.com", 993,
            "smtp.zoho.com", 465, "https://mailadmin.zoho.com",
            "20 mx2.zoho.com.\nverify.example.com. TXT provider-code", default);

        result.Ok.Should().BeTrue(result.Error);
        var domain = await db.MailDomains.SingleAsync();
        domain.Mode.Should().Be(MailDomainMode.External);
        domain.MailServerId.Should().BeNull();
        domain.RatePerHourMinor.Should().Be(0);
        domain.Domain.Should().Be("example.com");
        domain.DnsZone.Should().Contain("example.com. 3600 IN MX 10 mx.zoho.com.");
        domain.DnsZone.Should().Contain("zmail._domainkey.example.com. 3600 IN TXT");
        domain.DnsZone.Should().Contain("20 mx2.zoho.com.");
        domain.ExternalImapHost.Should().Be("imap.zoho.com");
        domain.ExternalSmtpPort.Should().Be(465);
    }

    [Fact]
    public async Task Dkim_owner_cannot_inject_an_extra_zone_record()
    {
        await using var db = Database();
        var result = await Service(db).CreateExternalDomainAsync(
            Guid.NewGuid(), "example.com", "Provider", "mx.provider.com", 10,
            null, "selector._domainkey evil.example", "v=DKIM1; p=abc", null,
            null, null, null, null, null, null, default);

        result.Ok.Should().BeFalse();
        result.Error.Should().Contain("valid DKIM record name");
        (await db.MailDomains.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Deleting_an_external_domain_does_not_require_a_managed_mail_server()
    {
        await using var db = Database();
        var workspaceId = Guid.NewGuid();
        var domain = new MailDomain
        {
            WorkspaceId = workspaceId,
            Mode = MailDomainMode.External,
            Domain = "example.com",
            ExternalProviderName = "Provider",
            Status = MailResourceStatus.Ready
        };
        db.MailDomains.Add(domain);
        await db.SaveChangesAsync();

        var result = await Service(db).DeleteDomainAsync(workspaceId, domain.Id, "example.com", default);

        result.Ok.Should().BeTrue(result.Error);
        (await db.MailDomains.CountAsync()).Should().Be(0);
    }

    private static HarboraDbContext Database() => new(
        new DbContextOptionsBuilder<HarboraDbContext>()
            .UseInMemoryDatabase("external-mail-" + Guid.NewGuid()).Options);

    private static MailPlatformService Service(
        HarboraDbContext db, FakeDockerEngine? docker = null, string? routePath = null, string? panelDomain = null)
    {
        docker ??= new FakeDockerEngine();
        var billing = new ResourceCreationBilling(
            db, new SystemClock(), Options.Create(new BillingOptions { Enabled = false }));
        var config = Config(routePath, panelDomain);
        return new MailPlatformService(
            db, new FakeServerEngineFactory(docker), new AllowQuota(), new PassthroughProtector(),
            new StalwartClient(new NoHttpFactory()), billing, new MailDnsInspector(new ScriptedMailDns()),
            new SystemClock(), new RecordingNotificationService(), new Harbora.Infrastructure.Monitoring.AlertDedup(db),
            Ingress(docker, routePath ?? Path.Combine(Path.GetTempPath(), "harbora-unused-" + Guid.NewGuid(), "mail.yml")),
            config, NullLogger<MailPlatformService>.Instance);
    }

    private static MailIngress Ingress(FakeDockerEngine docker, string routePath) => new(
        new FakeServerEngineFactory(docker), Options.Create(new HarboraRuntimeOptions()),
        Options.Create(new TraefikOptions()), Config(routePath, null), NullLogger<MailIngress>.Instance);

    private static IConfiguration Config(string? routePath, string? panelDomain) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mail:DynamicConfigPath"] = routePath,
            ["PANEL_DOMAIN"] = panelDomain
        }).Build();

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "harbora-mail-" + Guid.NewGuid().ToString("n"));
        public TempDir() => Directory.CreateDirectory(Path);
        public string File(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class AllowQuota : IQuotaService
    {
        public Task<WorkspaceUsage> GetUsageAsync(Guid workspaceId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<QuotaCheck> CanAddAppAsync(Guid workspaceId, string? size, Guid? excluded, CancellationToken ct) =>
            Task.FromResult(QuotaCheck.Ok);
        public Task<QuotaCheck> CanAddServiceAsync(Guid workspaceId, string? size, CancellationToken ct) =>
            Task.FromResult(QuotaCheck.Ok);
    }

    private sealed class NoHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("External providers use no HTTP API.");
    }
}
