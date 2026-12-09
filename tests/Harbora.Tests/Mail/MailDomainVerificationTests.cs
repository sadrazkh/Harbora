using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Harbora.Application.Abstractions;
using Harbora.Data;
using Harbora.Domain.Billing;
using Harbora.Domain.Common;
using Harbora.Domain.Identity;
using Harbora.Domain.Mail;
using Harbora.Infrastructure.Billing;
using Harbora.Infrastructure.Common;
using Harbora.Infrastructure.Deployments;
using Harbora.Infrastructure.Mail;
using Harbora.Infrastructure.Monitoring;
using Harbora.Infrastructure.Proxy;
using Harbora.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Harbora.Tests.Mail;

public sealed class MailDomainVerificationTests
{
    [Fact]
    public async Task A_new_domain_waits_for_its_ownership_token_without_touching_stalwart_or_the_wallet()
    {
        using var rig = new MailRig(billing: true);
        var workspace = rig.SeedWorkspace(balanceMinor: 10_000);

        var result = await rig.Service().CreateDomainAsync(workspace, "Example.ORG.", default);

        result.Ok.Should().BeTrue(result.Error);
        var domain = await rig.Db.MailDomains.IgnoreQueryFilters().SingleAsync();
        domain.Domain.Should().Be("example.org");
        domain.Status.Should().Be(MailResourceStatus.PendingVerification);
        domain.VerificationToken.Should().MatchRegex("^[0-9a-f]{32}$");
        domain.ProviderObjectId.Should().BeNull();
        domain.NextDnsCheckAt.Should().Be(rig.Clock.UtcNow + MailPlatformService.PendingRecheck);
        rig.Stalwart.Calls.Should().BeEmpty();
        (await rig.Db.BillingLedger.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await rig.Wallet(workspace)).Should().Be(10_000);
    }

    [Fact]
    public async Task Proving_ownership_creates_the_domain_in_stalwart_prepays_it_and_says_so()
    {
        using var rig = new MailRig(billing: true);
        var workspace = rig.SeedWorkspace(balanceMinor: 10_000);
        var domain = await rig.ClaimAsync(workspace, "example.org");
        rig.Dns.Txt["_harbora-verify.example.org"] = ["harbora-verify=" + domain.VerificationToken];

        var result = await rig.Service().CheckDomainAsync(workspace, domain.Id, default);

        result.Outcome.Should().Be(MailDomainCheckOutcome.Activated, result.Error);
        var row = await rig.Reload(domain.Id);
        row.Status.Should().Be(MailResourceStatus.Ready);
        row.VerifiedAt.Should().Be(rig.Clock.UtcNow);
        row.ProviderObjectId.Should().Be("domain-1");
        row.DnsZone.Should().Contain("_domainkey");
        row.DnsPassed.Should().Be(MailDnsChecks.Ownership);
        row.NextDnsCheckAt.Should().Be(rig.Clock.UtcNow, "the mail records are looked at on the next pass");
        rig.Stalwart.Calls.Should().Equal("x:Domain/set:create", "x:Domain/get");
        (await rig.Wallet(workspace)).Should().Be(10_000 - MailRig.DomainRate);
        var charge = await rig.Db.BillingLedger.IgnoreQueryFilters().SingleAsync();
        charge.ResourceId.Should().Be(domain.Id);
        charge.ResourceType.Should().Be(BilledResourceType.MailDomain);
        rig.Notifications.Notifications.Should().ContainSingle()
            .Which.Event.Should().Be(AlertEvent.MailDomainActivated);
    }

    [Fact]
    public async Task Without_the_token_the_claim_stays_pending_and_records_what_dns_said()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        var domain = await rig.ClaimAsync(workspace, "example.org");
        rig.Dns.Txt["_harbora-verify.example.org"] = ["harbora-verify=somebody-else"];

        var result = await rig.Service().CheckDomainAsync(workspace, domain.Id, default);

        result.Outcome.Should().Be(MailDomainCheckOutcome.StillPending);
        var row = await rig.Reload(domain.Id);
        row.Status.Should().Be(MailResourceStatus.PendingVerification);
        row.DnsCheckedAt.Should().Be(rig.Clock.UtcNow);
        StoredMailDnsCheck.Deserialize(row.DnsDetail).Should().ContainSingle()
            .Which.Verdict.Should().Be(MailDnsVerdict.Wrong);
        rig.Stalwart.Calls.Should().BeEmpty();
        rig.Notifications.Notifications.Should().BeEmpty();
    }

    [Fact]
    public async Task A_mailbox_cannot_be_created_on_a_pending_domain()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        var domain = await rig.ClaimAsync(workspace, "example.org");

        var result = await rig.Service().CreateMailboxAsync(workspace, domain.Id, "hello", "Hello", 100, default);

        result.Ok.Should().BeFalse();
        rig.Stalwart.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Pending_claims_on_one_name_do_not_block_each_other_and_the_first_proof_removes_the_rest()
    {
        using var rig = new MailRig();
        var squatter = rig.SeedWorkspace();
        var owner = rig.SeedWorkspace();
        var squat = await rig.ClaimAsync(squatter, "example.org");
        var real = await rig.ClaimAsync(owner, "example.org");
        rig.Dns.Txt["_harbora-verify.example.org"] = ["harbora-verify=" + real.VerificationToken];

        (await rig.Service().CheckDomainAsync(squatter, squat.Id, default)).Outcome
            .Should().Be(MailDomainCheckOutcome.StillPending, "the token published is the owner's");
        (await rig.Service().CheckDomainAsync(owner, real.Id, default)).Outcome
            .Should().Be(MailDomainCheckOutcome.Activated);

        var rows = await rig.Db.MailDomains.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        rows.Should().ContainSingle().Which.WorkspaceId.Should().Be(owner);
        var again = await rig.Service().CreateDomainAsync(squatter, "example.org", default);
        again.Ok.Should().BeFalse();
        again.Error.Should().Contain("already registered");
    }

    [Fact]
    public async Task A_workspace_cannot_claim_the_same_name_twice()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        await rig.ClaimAsync(workspace, "example.org");

        var result = await rig.Service().CreateDomainAsync(workspace, "example.org", default);

        result.Ok.Should().BeFalse();
        result.ErrorFa.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Pending_claims_count_against_the_domain_limit()
    {
        using var rig = new MailRig(maxDomains: 1);
        var workspace = rig.SeedWorkspace();
        await rig.ClaimAsync(workspace, "one.example");

        var result = await rig.Service().CreateDomainAsync(workspace, "two.example", default);

        result.Ok.Should().BeFalse();
        result.Error.Should().Contain("limit");
    }

    [Fact]
    public async Task A_proven_domain_the_wallet_cannot_pay_for_is_taken_back_out_of_stalwart_and_stays_pending()
    {
        using var rig = new MailRig(billing: true);
        var workspace = rig.SeedWorkspace(balanceMinor: 0);
        var domain = await rig.ClaimAsync(workspace, "example.org");
        rig.Dns.Txt["_harbora-verify.example.org"] = ["harbora-verify=" + domain.VerificationToken];

        var result = await rig.Service().CheckDomainAsync(workspace, domain.Id, default);

        result.Outcome.Should().Be(MailDomainCheckOutcome.Refused);
        result.ErrorFa.Should().NotBeNullOrWhiteSpace();
        rig.Stalwart.Calls.Should().Equal("x:Domain/set:create", "x:Domain/get", "x:Domain/set:destroy");
        var row = await rig.Reload(domain.Id);
        row.Status.Should().Be(MailResourceStatus.PendingVerification);
        row.ProviderObjectId.Should().BeNull();
        MailText.Pick(row.LastError, isFa: false).Should().Be(result.Error);
        MailText.Pick(row.LastError, isFa: true).Should().Be(result.ErrorFa);
        (await rig.Db.BillingLedger.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        rig.Notifications.Notifications.Should().BeEmpty();
    }

    [Fact]
    public async Task A_mail_server_that_refuses_the_domain_leaves_the_claim_pending_with_the_reason()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        var domain = await rig.ClaimAsync(workspace, "example.org");
        rig.Dns.Txt["_harbora-verify.example.org"] = ["harbora-verify=" + domain.VerificationToken];
        rig.Stalwart.RefuseCreate = true;

        var result = await rig.Service().CheckDomainAsync(workspace, domain.Id, default);

        result.Outcome.Should().Be(MailDomainCheckOutcome.Refused);
        var row = await rig.Reload(domain.Id);
        row.Status.Should().Be(MailResourceStatus.PendingVerification);
        row.LastError.Should().Contain("refused the domain");
    }

    [Fact]
    public async Task Losing_a_mail_record_that_was_working_raises_one_problem_a_day()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        var domain = await rig.ClaimAsync(workspace, "example.org");
        rig.Dns.Txt["_harbora-verify.example.org"] = ["harbora-verify=" + domain.VerificationToken];
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);
        rig.PublishWorkingMailRecords();

        var healthy = await rig.Service().CheckDomainAsync(workspace, domain.Id, default);
        healthy.Outcome.Should().Be(MailDomainCheckOutcome.Checked);
        (await rig.Reload(domain.Id)).DnsPassed.Should().HaveFlag(MailDnsChecks.MailFlow);
        (await rig.Reload(domain.Id)).NextDnsCheckAt.Should().Be(rig.Clock.UtcNow + MailPlatformService.ReadyRecheck);

        var broken = new[] { new DnsMxRecord(1, "aspmx.l.google.com") };
        rig.Dns.Mx["example.org"] = broken;
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);
        (await rig.Reload(domain.Id)).DnsPassed.Should().NotHaveFlag(MailDnsChecks.Mx);
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);
        // Fixed and broken again the same day: a second loss, but the same day's message.
        rig.Dns.Mx["example.org"] = [new DnsMxRecord(10, MailRig.MailHost)];
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);
        rig.Dns.Mx["example.org"] = broken;
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);

        var problem = rig.Notifications.Notifications.Where(n => n.Event == AlertEvent.MailDomainDnsProblem).ToList();
        problem.Should().ContainSingle("a record that stays broken is not news, and one day gets one message");
        problem[0].Severity.Should().Be(AlertSeverity.Warning);
        problem[0].Data.Get("Problems").Should().Contain("MX");
        problem[0].Data.Get("ProblemsFa").Should().NotBeNullOrWhiteSpace();

        rig.Clock.UtcNow += TimeSpan.FromDays(1);
        rig.Dns.Mx["example.org"] = [new DnsMxRecord(10, MailRig.MailHost)];
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);
        rig.Dns.Mx["example.org"] = broken;
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);
        rig.Notifications.Notifications.Count(n => n.Event == AlertEvent.MailDomainDnsProblem).Should().Be(2);
    }

    [Fact]
    public async Task A_lookup_that_does_not_answer_keeps_the_last_real_answer_and_raises_nothing()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        var domain = await rig.ClaimAsync(workspace, "example.org");
        rig.Dns.Txt["_harbora-verify.example.org"] = ["harbora-verify=" + domain.VerificationToken];
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);
        rig.PublishWorkingMailRecords();
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);

        rig.Dns.Failing = true;
        await rig.Service().CheckDomainAsync(workspace, domain.Id, default);

        (await rig.Reload(domain.Id)).DnsPassed.Should().HaveFlag(MailDnsChecks.MailFlow);
        rig.Notifications.Notifications.Should().NotContain(n => n.Event == AlertEvent.MailDomainDnsProblem);
    }

    [Fact]
    public async Task Claims_older_than_a_week_are_removed_and_active_domains_are_not()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        var old = await rig.ClaimAsync(workspace, "old.example");
        var active = await rig.ClaimAsync(workspace, "active.example");
        rig.Dns.Txt["_harbora-verify.active.example"] = ["harbora-verify=" + active.VerificationToken];
        await rig.Service().CheckDomainAsync(workspace, active.Id, default);
        rig.Clock.UtcNow += MailPlatformService.PendingClaimLifetime + TimeSpan.FromMinutes(1);
        var fresh = await rig.ClaimAsync(workspace, "fresh.example");

        var removed = await rig.Service().RemoveExpiredClaimsAsync(default);

        removed.Should().Be(1);
        var left = await rig.Db.MailDomains.IgnoreQueryFilters().AsNoTracking().Select(x => x.Id).ToListAsync();
        left.Should().BeEquivalentTo([active.Id, fresh.Id]);
        left.Should().NotContain(old.Id);
    }

    [Fact]
    public async Task Deleting_a_pending_claim_needs_neither_stalwart_nor_a_ready_server()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        var domain = await rig.ClaimAsync(workspace, "example.org");
        rig.MailServer.Status = MailServerStatus.Failed;
        await rig.Db.SaveChangesAsync();

        var result = await rig.Service().DeleteDomainAsync(workspace, domain.Id, "example.org", default);

        result.Ok.Should().BeTrue(result.Error);
        rig.Stalwart.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_external_domain_cannot_take_a_name_another_workspace_owns_but_can_take_one_only_claimed()
    {
        using var rig = new MailRig();
        var claimer = rig.SeedWorkspace();
        var other = rig.SeedWorkspace();
        await rig.ClaimAsync(claimer, "example.org");

        var external = await rig.Service().CreateExternalDomainAsync(
            other, "example.org", "Zoho", "mx.zoho.com", 10, null, null, null, null,
            null, null, null, null, null, null, default);

        external.Ok.Should().BeTrue(external.Error);
        var third = await rig.Service().CreateExternalDomainAsync(
            rig.SeedWorkspace(), "example.org", "Zoho", "mx.zoho.com", 10, null, null, null, null,
            null, null, null, null, null, null, default);
        third.Ok.Should().BeFalse();
    }
}

/// <summary>
/// A mail service over an in-memory store with a ready Stalwart server, a scripted DNS and a
/// scripted Stalwart. The store is read through the system scope, as the background verifier does.
/// </summary>
internal sealed class MailRig : IDisposable
{
    public const long DomainRate = 250;
    public const string MailHost = "mail.platform.example";
    public const string MailHostAddress = "203.0.113.25";

    private readonly bool _billing;

    private readonly string _store = "mail-verify-" + Guid.NewGuid();

    public MailRig(bool billing = false, int maxDomains = 0)
    {
        _billing = billing;
        Db = NewContext();
        var host = new Harbora.Domain.Servers.Server { Name = "panel", Hostname = MailHostAddress };
        Db.Servers.Add(host);
        MailServer = new MailServer
        {
            ServerId = host.Id,
            PublicHostname = MailHost,
            ApiBaseUrl = "http://harbora-mail:8080",
            EncryptedAdminUser = "admin",
            EncryptedAdminPassword = "secret",
            Status = MailServerStatus.Ready,
            IsActive = true,
            DomainRatePerHourMinor = DomainRate,
            MailboxRatePerHourMinor = 100,
            MaxDomainsPerWorkspace = maxDomains
        };
        Db.MailServers.Add(MailServer);
        Db.SaveChanges();
        Dns.Addresses[MailHost] = [MailHostAddress];
    }

    public HarboraDbContext Db { get; }
    public MailServer MailServer { get; }
    public FixedClock Clock { get; } = new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
    public ScriptedMailDns Dns { get; } = new();
    public ScriptedStalwart Stalwart { get; } = new();
    public RecordingNotificationService Notifications { get; } = new();

    /// <summary>Another context over the same store, as a fresh scope would get.</summary>
    public HarboraDbContext NewContext() => new(new DbContextOptionsBuilder<HarboraDbContext>()
        .UseInMemoryDatabase(_store).Options);

    public MailPlatformService Service() => Service(Db);

    public MailPlatformService Service(HarboraDbContext db)
    {
        var engines = new FakeServerEngineFactory(new FakeDockerEngine());
        // The mail server here is never provisioned, so the route path is never written.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mail:DynamicConfigPath"] = Path.Combine(Path.GetTempPath(), "harbora-unused", _store, "mail.yml")
        }).Build();
        return new(
            db, engines, new AllowQuota(), new PassthroughProtector(),
            new StalwartClient(Stalwart), new ResourceCreationBilling(db, Clock, Options.Create(new BillingOptions { Enabled = _billing })),
            new MailDnsInspector(Dns), Clock, Notifications, new AlertDedup(db),
            new MailIngress(engines, Options.Create(new HarboraRuntimeOptions()), Options.Create(new TraefikOptions()),
                config, NullLogger<MailIngress>.Instance),
            config, NullLogger<MailPlatformService>.Instance);
    }

    public Guid SeedWorkspace(long balanceMinor = 10_000)
    {
        var workspace = new Workspace { Name = "Acme", Slug = "acme-" + Guid.NewGuid().ToString("n")[..8] };
        Db.Workspaces.Add(workspace);
        Db.Wallets.Add(new Wallet { WorkspaceId = workspace.Id, BalanceMinor = balanceMinor });
        Db.SaveChanges();
        return workspace.Id;
    }

    public async Task<MailDomain> ClaimAsync(Guid workspaceId, string name)
    {
        var result = await Service().CreateDomainAsync(workspaceId, name, default);
        result.Ok.Should().BeTrue(result.Error);
        return await Db.MailDomains.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.WorkspaceId == workspaceId && x.Domain == name);
    }

    public Task<MailDomain> Reload(Guid id)
    {
        Db.ChangeTracker.Clear();
        return Db.MailDomains.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == id);
    }

    public async Task<long> Wallet(Guid workspaceId) =>
        (await Db.Wallets.IgnoreQueryFilters().AsNoTracking().SingleAsync(w => w.WorkspaceId == workspaceId)).BalanceMinor;

    /// <summary>MX, SPF, DKIM and DMARC exactly as the zone Stalwart handed back asks for them.</summary>
    public void PublishWorkingMailRecords()
    {
        Dns.Mx["example.org"] = [new DnsMxRecord(10, MailHost)];
        Dns.Txt["example.org"] = ["v=spf1 mx -all"];
        Dns.Txt["_dmarc.example.org"] = ["v=DMARC1; p=quarantine"];
        Dns.Txt["harbora._domainkey.example.org"] = ["v=DKIM1; k=rsa; p=" + ScriptedStalwart.DkimKey];
    }

    public void Dispose() => Db.Dispose();

    private sealed class AllowQuota : IQuotaService
    {
        public Task<WorkspaceUsage> GetUsageAsync(Guid workspaceId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<QuotaCheck> CanAddAppAsync(Guid workspaceId, string? size, Guid? excluded, CancellationToken ct) =>
            Task.FromResult(QuotaCheck.Ok);
        public Task<QuotaCheck> CanAddServiceAsync(Guid workspaceId, string? size, CancellationToken ct) =>
            Task.FromResult(QuotaCheck.Ok);
    }
}

/// <summary>Answers DNS questions from dictionaries; a name with nothing set has no records.</summary>
internal sealed class ScriptedMailDns : IMailDnsLookup
{
    public Dictionary<string, string[]> Txt { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DnsMxRecord[]> Mx { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string[]> Addresses { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Failing { get; set; }

    public Task<DnsAnswer<string>> TxtAsync(string name, CancellationToken ct) => Answer(Txt, name);
    public Task<DnsAnswer<DnsMxRecord>> MxAsync(string name, CancellationToken ct) => Answer(Mx, name);
    public Task<DnsAnswer<string>> AddressesAsync(string host, CancellationToken ct) => Answer(Addresses, host);
    public Task<DnsAnswer<string>> ReverseAsync(string address, CancellationToken ct) => Task.FromResult(DnsAnswer<string>.None);

    private Task<DnsAnswer<T>> Answer<T>(Dictionary<string, T[]> records, string name) =>
        Task.FromResult(Failing
            ? DnsAnswer<T>.Failure("timed out")
            : records.TryGetValue(name, out var values) ? DnsAnswer<T>.Of(values) : DnsAnswer<T>.None);
}

/// <summary>Stands in for Stalwart's JMAP management endpoint and records each method called.</summary>
internal sealed class ScriptedStalwart : HttpMessageHandler, IHttpClientFactory
{
    public const string DkimKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAtest";

    public List<string> Calls { get; } = [];
    public bool RefuseCreate { get; set; }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var call = json.RootElement.GetProperty("methodCalls")[0];
        var method = call[0].GetString()!;
        var args = call[1];
        string response;
        if (method == "x:Domain/get")
        {
            Calls.Add(method);
            var zone = "example.org. 3600 IN MX 10 " + MailRig.MailHost + ".\n" +
                       "example.org. 3600 IN TXT \"v=spf1 mx -all\"\n" +
                       "harbora._domainkey.example.org. 3600 IN TXT \"v=DKIM1; k=rsa; p=" + DkimKey + "\"\n" +
                       "_dmarc.example.org. 3600 IN TXT \"v=DMARC1; p=quarantine\"\n";
            response = JsonSerializer.Serialize(new
            {
                methodResponses = new object[] { new object[] { method, new { list = new[] { new { dnsZoneFile = zone } } }, "dns" } }
            });
        }
        else if (args.TryGetProperty("destroy", out _))
        {
            Calls.Add(method + ":destroy");
            response = $$"""{"methodResponses":[["{{method}}",{"destroyed":["domain-1"]},"destroy"]]}""";
        }
        else
        {
            Calls.Add(method + ":create");
            response = "{\"methodResponses\":[[\"" + method + "\"," + (RefuseCreate
                ? """{"notCreated":{"new":{"type":"forbidden"}}}"""
                : """{"created":{"new":{"id":"domain-1"}}}""") + ",\"create\"]]}";
        }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(response, Encoding.UTF8, "application/json")
        };
    }
}
