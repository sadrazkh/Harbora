using FluentAssertions;
using Harbora.Application.Abstractions;
using Harbora.Data;
using Harbora.Domain.Common;
using Harbora.Domain.Mail;
using Harbora.Infrastructure.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harbora.Tests.Mail;

public sealed class MailDomainVerifierTests
{
    [Fact]
    public async Task A_pass_activates_a_proven_claim_without_anyone_pressing_anything()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        var domain = await rig.ClaimAsync(workspace, "example.org");
        rig.Dns.Txt["_harbora-verify.example.org"] = ["harbora-verify=" + domain.VerificationToken];
        rig.Clock.UtcNow += MailPlatformService.PendingRecheck;

        var checkedCount = await Verifier(rig).RunAsync(default);

        checkedCount.Should().Be(1);
        (await rig.Reload(domain.Id)).Status.Should().Be(MailResourceStatus.Ready);
        rig.Notifications.Notifications.Should().ContainSingle()
            .Which.Event.Should().Be(AlertEvent.MailDomainActivated);
    }

    [Fact]
    public async Task A_claim_is_not_asked_about_again_before_its_next_check()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        await rig.ClaimAsync(workspace, "example.org");

        (await Verifier(rig).RunAsync(default)).Should().Be(0);
        rig.Clock.UtcNow += MailPlatformService.PendingRecheck;
        (await Verifier(rig).RunAsync(default)).Should().Be(1);
        (await Verifier(rig).RunAsync(default)).Should().Be(0);
    }

    [Fact]
    public async Task A_suspended_or_archived_workspace_is_left_alone()
    {
        using var rig = new MailRig();
        var suspended = rig.SeedWorkspace();
        var archived = rig.SeedWorkspace();
        var a = await rig.ClaimAsync(suspended, "a.example");
        var b = await rig.ClaimAsync(archived, "b.example");
        rig.Dns.Txt["_harbora-verify.a.example"] = ["harbora-verify=" + a.VerificationToken];
        rig.Dns.Txt["_harbora-verify.b.example"] = ["harbora-verify=" + b.VerificationToken];
        (await rig.Db.Workspaces.IgnoreQueryFilters().SingleAsync(w => w.Id == suspended)).IsSuspended = true;
        (await rig.Db.Workspaces.IgnoreQueryFilters().SingleAsync(w => w.Id == archived)).ArchivedAt = rig.Clock.UtcNow;
        await rig.Db.SaveChangesAsync();
        rig.Clock.UtcNow += MailPlatformService.PendingRecheck;

        (await Verifier(rig).RunAsync(default)).Should().Be(0);
        (await rig.Reload(a.Id)).Status.Should().Be(MailResourceStatus.PendingVerification);
        rig.Stalwart.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_active_domain_from_before_verification_existed_is_checked_on_the_first_pass()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        rig.Db.MailDomains.Add(new MailDomain
        {
            WorkspaceId = workspace, MailServerId = rig.MailServer.Id, Domain = "example.org",
            ProviderObjectId = "domain-1", Status = MailResourceStatus.Ready, RatePerHourMinor = 1,
            VerifiedAt = rig.Clock.UtcNow
        });
        await rig.Db.SaveChangesAsync();
        rig.PublishWorkingMailRecords();

        (await Verifier(rig).RunAsync(default)).Should().Be(1);

        var row = await rig.Db.MailDomains.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        row.DnsCheckedAt.Should().Be(rig.Clock.UtcNow);
        row.NextDnsCheckAt.Should().Be(rig.Clock.UtcNow + MailPlatformService.ReadyRecheck);
        rig.Notifications.Notifications.Should().BeEmpty("a first look has nothing to compare against");
    }

    [Fact]
    public async Task A_pass_removes_claims_that_never_proved_anything()
    {
        using var rig = new MailRig();
        var workspace = rig.SeedWorkspace();
        await rig.ClaimAsync(workspace, "example.org");
        rig.Clock.UtcNow += MailPlatformService.PendingClaimLifetime + TimeSpan.FromMinutes(1);

        await Verifier(rig).RunAsync(default);

        (await rig.Db.MailDomains.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    private static MailDomainVerifier Verifier(MailRig rig)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => rig.NewContext());
        services.AddSingleton<ISystemClock>(rig.Clock);
        services.AddScoped(sp => rig.Service(sp.GetRequiredService<HarboraDbContext>()));
        var provider = services.BuildServiceProvider();
        return new MailDomainVerifier(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MailDomainVerifier>.Instance);
    }
}
