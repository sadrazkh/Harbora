using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Harbora.Application.Abstractions;
using Harbora.Data;
using Harbora.Domain.Billing;
using Harbora.Domain.Common;
using Harbora.Domain.Mail;
using Harbora.Domain.Networking;
using Harbora.Domain.Notifications;
using Harbora.Infrastructure.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Harbora.Infrastructure.Mail;

public sealed record MailOperationResult(bool Ok, string? Secret = null, string? Error = null, string? ErrorFa = null);

public enum MailDomainCheckOutcome
{
    /// <summary>An active domain's records were checked.</summary>
    Checked = 0,
    /// <summary>Ownership was proven on this check; the domain now exists in Stalwart and is billed.</summary>
    Activated = 1,
    /// <summary>The ownership token is not published (or not yet visible).</summary>
    StillPending = 2,
    NotFound = 3,
    /// <summary>Ownership is proven but the domain could not be activated; the reason is in the error.</summary>
    Refused = 4
}

public sealed record MailDomainCheckResult(
    MailDomainCheckOutcome Outcome, MailDnsReport? Report = null, string? Error = null, string? ErrorFa = null);

/// <summary>Bilingual text in a single column: English on the first line, Persian on the second.</summary>
public static class MailText
{
    public static string Both(string en, string fa) => en + "\n" + fa;

    public static string? Pick(string? text, bool isFa)
    {
        if (text is null) return null;
        var lines = text.Split('\n', 2);
        return lines.Length == 2 && isFa ? lines[1] : lines[0];
    }
}

public sealed class MailPlatformService(
    HarboraDbContext db,
    IServerEngineFactory engines,
    IQuotaService quotas,
    ISecretProtector protector,
    StalwartClient stalwart,
    Harbora.Infrastructure.Billing.ResourceCreationBilling creationBilling,
    MailDnsInspector inspector,
    ISystemClock clock,
    INotificationService notifications,
    Harbora.Infrastructure.Monitoring.AlertDedup dedup,
    MailIngress ingress,
    IConfiguration config,
    ILogger<MailPlatformService> logger)
{
    /// <summary>How often a pending domain's ownership token is looked for.</summary>
    public static readonly TimeSpan PendingRecheck = TimeSpan.FromMinutes(5);

    /// <summary>How often an active domain's MX/SPF/DKIM/DMARC are looked at.</summary>
    public static readonly TimeSpan ReadyRecheck = TimeSpan.FromHours(6);

    /// <summary>
    /// How long an unproven claim lives. Long enough for a customer waiting on whoever controls their
    /// DNS; short enough that a name typed by mistake (or on purpose by someone else) does not sit in
    /// the list for ever. Nothing exists in Stalwart for a pending claim, so removing it is only a row.
    /// </summary>
    public static readonly TimeSpan PendingClaimLifetime = TimeSpan.FromDays(7);

    private static readonly Regex DomainPattern = new(
        "^(?=.{1,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]{2,63}$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LocalPattern = new(
        "^[a-z0-9](?:[a-z0-9.!#$%&'*+/=?^_`{|}~-]{0,62}[a-z0-9])?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DnsOwnerPattern = new(
        "^(?:[a-z0-9_](?:[a-z0-9_-]{0,61}[a-z0-9_])?\\.)*[a-z0-9_](?:[a-z0-9_-]{0,61}[a-z0-9_])?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public async Task<MailOperationResult> ProvisionAsync(
        Guid serverId, string hostname, string apiBaseUrl, string image,
        string adminUser, string? adminPassword, long? domainRate, long? mailboxRate,
        int maxDomains, int maxMailboxes, CancellationToken ct)
    {
        if (await db.MailServers.IgnoreQueryFilters().AnyAsync(x => x.IsActive, ct))
            return new(false, Error: "An active platform mail server already exists.");
        hostname = NormalizeDomain(hostname);
        if (!DomainPattern.IsMatch(hostname))
            return new(false, Error: "Enter a valid public mail hostname.");
        if (ReservedHosts.IsReserved(hostname, ReservedHosts.ForPlatform(
                config["PANEL_DOMAIN"], config["NodeAgent:PublicUrl"], config["Storage:S3:PublicEndpoint"])))
            return Refuse(
                $"'{hostname}' is one of the platform's own host names; give the mail server a name of its own, such as mail.example.com.",
                $"«{hostname}» یکی از نام‌های خودِ سامانه است؛ برای سرور ایمیل نام جدایی مثل mail.example.com بگذار.");
        if (domainRate is null || domainRate < 0 || mailboxRate is null || mailboxRate < 0)
            return new(false, Error: "Both hourly prices must be set; zero means deliberately free.");

        var host = await db.Servers.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.Id == serverId, ct);
        if (host is null) return new(false, Error: "The selected server no longer exists.");
        // On the panel's own host the panel reaches Stalwart over the mail network, so the URL may be
        // left out; anywhere else it must be given, because nothing else can know it.
        if (string.IsNullOrWhiteSpace(apiBaseUrl) && host.IsLocal) apiBaseUrl = MailIngress.LocalManagementUrl;
        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var api)
            || api.Scheme is not ("http" or "https"))
            return new(false, Error: "The management API URL must be an absolute HTTP or HTTPS URL.");

        var generated = string.IsNullOrWhiteSpace(adminPassword)
            ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            : adminPassword;
        adminUser = string.IsNullOrWhiteSpace(adminUser) ? "admin" : adminUser.Trim();

        var row = new MailServer
        {
            ServerId = serverId,
            PublicHostname = hostname,
            ApiBaseUrl = apiBaseUrl.TrimEnd('/'),
            Image = string.IsNullOrWhiteSpace(image) ? "stalwartlabs/stalwart:v0.16" : image.Trim(),
            EncryptedAdminUser = protector.Protect(adminUser),
            EncryptedAdminPassword = protector.Protect(generated),
            DomainRatePerHourMinor = domainRate,
            MailboxRatePerHourMinor = mailboxRate,
            MaxDomainsPerWorkspace = Math.Max(0, maxDomains),
            MaxMailboxesPerWorkspace = Math.Max(0, maxMailboxes)
        };
        db.MailServers.Add(row);
        await db.SaveChangesAsync(ct);

        try
        {
            var docker = await engines.ResolveAsync(serverId, ct);
            await docker.PullImageAsync(row.Image, new Progress<string>(_ => { }), ct);
            await docker.EnsureNetworkAsync("harbora-mail", ct);
            await docker.EnsureVolumeAsync("harbora-mail-config", ct);
            await docker.EnsureVolumeAsync("harbora-mail-data", ct);
            await RunContainerAsync(docker, row, adminUser + ":" + generated, host.IsLocal, ct);

            // The container can take a moment to initialise. The operator can use Test/activate if
            // the first probe races startup; provisioning itself remains successful.
            row.Status = MailServerStatus.Provisioning;
            await db.SaveChangesAsync(ct);
            // Beside Traefik: the HTTPS route and the network the proxy and panel need. An incomplete
            // route is reported on the server rather than failing a container that is running.
            if (host.IsLocal && await ingress.SyncAsync(db, ct) is { } problem)
            {
                row.LastError = Clip(problem, 2048);
                await db.SaveChangesAsync(ct);
            }
            return new(true, Secret: generated);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            row.Status = MailServerStatus.Failed;
            row.LastError = ex.Message;
            await db.SaveChangesAsync(CancellationToken.None);
            return new(false, Error: ex.Message);
        }
    }

    public async Task<MailOperationResult> CompleteSetupAsync(
        Guid id, string permanentUser, string permanentPassword, CancellationToken ct)
    {
        var server = await db.MailServers.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (server is null) return new(false, Error: "Mail server not found.");
        if (string.IsNullOrWhiteSpace(permanentUser) || string.IsNullOrWhiteSpace(permanentPassword))
            return new(false, Error: "Enter the permanent administrator created by the Stalwart setup wizard.");

        var test = await stalwart.TestAsync(
            server.ApiBaseUrl, permanentUser.Trim(), permanentPassword, ct);
        if (!test.Succeeded)
        {
            server.Status = MailServerStatus.Failed;
            server.LastError = test.Error;
            await db.SaveChangesAsync(ct);
            return new(false, Error: test.Error);
        }

        var recovery = User(server) + ":" + Password(server);
        var isLocal = await db.Servers.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == server.ServerId).Select(s => s.IsLocal).FirstOrDefaultAsync(ct);
        try
        {
            var docker = await engines.ResolveAsync(server.ServerId, ct);
            await docker.RemoveContainerAsync(server.ContainerName, force: true, ct);
            await RunContainerAsync(docker, server, recoveryAdmin: null, isLocal, ct);
            server.EncryptedAdminUser = protector.Protect(permanentUser.Trim());
            server.EncryptedAdminPassword = protector.Protect(permanentPassword);
            server.Status = MailServerStatus.Ready;
            server.LastError = null;
            await db.SaveChangesAsync(ct);
            if (isLocal && await ingress.SyncAsync(db, ct) is { } problem)
            {
                server.LastError = Clip(problem, 2048);
                await db.SaveChangesAsync(ct);
            }
            return new(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Restore the bootstrap container so the operator is not locked out by a failed
            // recreation. It stays visibly failed and can be retried after the port/runtime issue.
            try
            {
                var docker = await engines.ResolveAsync(server.ServerId, CancellationToken.None);
                await RunContainerAsync(docker, server, recovery, isLocal, CancellationToken.None);
            }
            catch { }
            server.Status = MailServerStatus.Failed;
            server.LastError = ex.Message;
            await db.SaveChangesAsync(CancellationToken.None);
            return new(false, Error: ex.Message);
        }
    }

    public async Task<MailOperationResult> UpdateOfferAsync(
        Guid id, long? domainRate, long? mailboxRate, int maxDomains, int maxMailboxes, CancellationToken ct)
    {
        if (domainRate is null || domainRate < 0 || mailboxRate is null || mailboxRate < 0)
            return new(false, Error: "Both prices must be set and cannot be negative.");
        var server = await db.MailServers.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (server is null) return new(false, Error: "Mail server not found.");
        server.DomainRatePerHourMinor = domainRate;
        server.MailboxRatePerHourMinor = mailboxRate;
        server.MaxDomainsPerWorkspace = Math.Max(0, maxDomains);
        server.MaxMailboxesPerWorkspace = Math.Max(0, maxMailboxes);
        await db.SaveChangesAsync(ct);
        return new(true);
    }

    /// <summary>
    /// Claims a managed domain for the workspace. The claim waits for its ownership token
    /// (<see cref="MailResourceStatus.PendingVerification"/>): nothing is created in Stalwart and
    /// nothing is charged until <see cref="CheckDomainAsync"/> sees the token. Before this, the first
    /// workspace to type a name owned it everywhere with no proof, and could hold a stranger's domain.
    /// </summary>
    public async Task<MailOperationResult> CreateDomainAsync(Guid workspaceId, string name, CancellationToken ct)
    {
        name = NormalizeDomain(name);
        if (!DomainPattern.IsMatch(name))
            return Refuse("Enter a valid domain name.", "یک نام دامنه‌ی معتبر وارد کن.");
        await using var reservation = await quotas.AcquireCreationLockAsync(workspaceId, ct);
        var server = await ReadyServerAsync(ct);
        if (server is null) return new(false, Error: "The platform mail server is not ready.");
        if (server.DomainRatePerHourMinor is null)
            return new(false, Error: "The provider has not priced email domains.");
        if (await NameTakenAsync(workspaceId, name, ct) is { } taken) return taken;
        // Pending claims count: otherwise one workspace could hold any number of unproven names.
        var count = await db.MailDomains.IgnoreQueryFilters().CountAsync(x => x.WorkspaceId == workspaceId, ct);
        if (server.MaxDomainsPerWorkspace > 0 && count >= server.MaxDomainsPerWorkspace)
            return new(false, Error: $"This workspace has reached its {server.MaxDomainsPerWorkspace} mail-domain limit.");

        var now = clock.UtcNow;
        db.MailDomains.Add(new MailDomain
        {
            WorkspaceId = workspaceId,
            MailServerId = server.Id,
            Domain = name,
            Status = MailResourceStatus.PendingVerification,
            VerificationToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            RatePerHourMinor = server.DomainRatePerHourMinor.Value,
            CreatedAt = now,
            NextDnsCheckAt = now + PendingRecheck
        });
        await db.SaveChangesAsync(ct);
        await reservation.CommitAsync(ct);
        return new(true);
    }

    /// <summary>
    /// Looks the domain's records up and acts on them. A pending domain whose ownership token is
    /// published is activated here: created in Stalwart, first hour prepaid, rival pending claims on
    /// the same name removed. An active domain's MX/SPF/DKIM/DMARC are recorded, and losing one that
    /// mail depends on raises <see cref="AlertEvent.MailDomainDnsProblem"/>. Used by the page's
    /// "Check now" button and by <see cref="MailDomainVerifier"/>; sessionless-safe either way.
    /// </summary>
    public async Task<MailDomainCheckResult> CheckDomainAsync(Guid workspaceId, Guid domainId, CancellationToken ct)
    {
        var domain = await db.MailDomains.IgnoreQueryFilters().FirstOrDefaultAsync(
            x => x.Id == domainId && x.WorkspaceId == workspaceId && x.Mode == MailDomainMode.Managed, ct);
        if (domain is null) return new(MailDomainCheckOutcome.NotFound);
        if (domain.Status is not (MailResourceStatus.PendingVerification or MailResourceStatus.Ready))
            return new(MailDomainCheckOutcome.Refused, null,
                "This domain cannot be checked in its current state.",
                "این دامنه در وضعیت فعلی‌اش قابل بررسی نیست.");
        var server = domain.MailServerId is { } serverId
            ? await db.MailServers.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == serverId, ct)
            : null;
        if (server is null)
            return new(MailDomainCheckOutcome.Refused, null,
                "The platform mail server for this domain no longer exists.",
                "سرور ایمیل پلتفرم برای این دامنه دیگر وجود ندارد.");

        var report = await inspector.InspectAsync(MailDnsInspector.ExpectationFor(domain, server.PublicHostname), ct);
        var now = clock.UtcNow;
        var previous = domain.DnsPassed;
        // A lookup that did not answer keeps what the last real answer said, rather than flipping a
        // working domain to broken (and notifying) because a resolver timed out once.
        var unanswered = report.Records.Where(r => r.Verdict == MailDnsVerdict.NotChecked)
            .Aggregate(MailDnsChecks.None, (all, r) => all | r.Check);
        var passed = report.Passed | (previous & unanswered);
        domain.DnsCheckedAt = now;
        domain.DnsDetail = StoredMailDnsCheck.Serialize(report);

        if (domain.Status == MailResourceStatus.PendingVerification)
        {
            domain.DnsPassed = passed;
            domain.NextDnsCheckAt = now + PendingRecheck;
            await db.SaveChangesAsync(ct);
            return report.OwnershipProven
                ? await ActivateAsync(workspaceId, domainId, report, ct)
                : new(MailDomainCheckOutcome.StillPending, report);
        }

        domain.DnsPassed = passed | MailDnsChecks.Ownership;
        domain.NextDnsCheckAt = now + ReadyRecheck;
        await db.SaveChangesAsync(ct);

        var lost = previous & MailDnsChecks.MailFlow & ~passed;
        if (lost != MailDnsChecks.None) await NotifyDnsProblemAsync(domain, report, lost, now, ct);
        return new(MailDomainCheckOutcome.Checked, report);
    }

    /// <summary>Removes pending claims older than <see cref="PendingClaimLifetime"/>. Returns how many.</summary>
    public async Task<int> RemoveExpiredClaimsAsync(CancellationToken ct)
    {
        var cutoff = clock.UtcNow - PendingClaimLifetime;
        var expired = await db.MailDomains.IgnoreQueryFilters()
            .Where(x => x.Status == MailResourceStatus.PendingVerification && x.CreatedAt < cutoff)
            .ToListAsync(ct);
        if (expired.Count == 0) return 0;
        db.MailDomains.RemoveRange(expired);
        await db.SaveChangesAsync(ct);
        return expired.Count;
    }

    private async Task<MailDomainCheckResult> ActivateAsync(
        Guid workspaceId, Guid domainId, MailDnsReport report, CancellationToken ct)
    {
        await using var reservation = await quotas.AcquireCreationLockAsync(workspaceId, ct);
        var domain = await db.MailDomains.IgnoreQueryFilters().FirstOrDefaultAsync(
            x => x.Id == domainId && x.WorkspaceId == workspaceId, ct);
        if (domain is null) return new(MailDomainCheckOutcome.NotFound);
        // A second click or the background pass may have activated it while this one waited for the lock.
        if (domain.Status != MailResourceStatus.PendingVerification) return new(MailDomainCheckOutcome.Checked, report);

        if (await db.MailDomains.IgnoreQueryFilters().AnyAsync(
                x => x.Domain == domain.Domain && x.Id != domain.Id && x.Status != MailResourceStatus.PendingVerification, ct))
            return await KeepPendingAsync(domain, report, reservation,
                "Another workspace already owns this domain on this platform.",
                "فضای کاری دیگری مالک این دامنه در این پلتفرم است.", ct);
        var server = await ReadyServerAsync(ct);
        if (server is null || server.Id != domain.MailServerId)
            return await KeepPendingAsync(domain, report, reservation,
                "Ownership is proven, but the platform mail server is not ready. The domain is activated as soon as it is.",
                "مالکیت ثابت شد، ولی سرور ایمیل پلتفرم آماده نیست. دامنه به‌محض آماده شدن سرور فعال می‌شود.", ct);
        if (server.DomainRatePerHourMinor is not { } rate)
            return await KeepPendingAsync(domain, report, reservation,
                "Ownership is proven, but the provider has not priced email domains yet.",
                "مالکیت ثابت شد، ولی ارائه‌دهنده هنوز برای دامنه‌ی ایمیل قیمت تعیین نکرده.", ct);

        var remote = await stalwart.CreateDomainAsync(server.ApiBaseUrl, User(server), Password(server), domain.Domain, ct);
        if (!remote.Succeeded)
            return await KeepPendingAsync(domain, report, reservation,
                $"Ownership is proven, but the mail server refused the domain: {remote.Error}",
                $"مالکیت ثابت شد، ولی سرور ایمیل دامنه را نپذیرفت: {remote.Error}", ct);

        var now = clock.UtcNow;
        domain.ProviderObjectId = remote.Id;
        domain.Status = MailResourceStatus.Ready;
        domain.VerifiedAt = now;
        domain.RatePerHourMinor = rate;
        domain.LastError = null;
        domain.DnsPassed = MailDnsChecks.Ownership;
        // The mail records are new to the customer; the next pass (or "Check now") looks at them.
        domain.DnsDetail = null;
        domain.NextDnsCheckAt = now;
        if (remote.Id is not null)
        {
            var dns = await stalwart.GetDomainDnsAsync(server.ApiBaseUrl, User(server), Password(server), remote.Id, ct);
            if (dns.Succeeded) domain.DnsZone = dns.Zone;
        }
        var rivals = await db.MailDomains.IgnoreQueryFilters()
            .Where(x => x.Domain == domain.Domain && x.Id != domain.Id && x.Status == MailResourceStatus.PendingVerification)
            .ToListAsync(ct);
        db.MailDomains.RemoveRange(rivals);

        try
        {
            await creationBilling.SaveAsync(workspaceId,
                [new(BilledResourceType.MailDomain, domain.Id, domain.Domain, null, ServerId: null, rate)], ct);
            await reservation.CommitAsync(ct);
        }
        catch (CreationPaymentRequiredException ex)
        {
            // Proven but not paid for: take the domain back out of Stalwart and leave the claim
            // pending with the reason, so a top-up and the next check finish the job. The refusal
            // is thrown before anything is written, so dropping the tracked changes undoes it all.
            if (remote.Id is not null)
                await stalwart.DeleteDomainAsync(server.ApiBaseUrl, User(server), Password(server), remote.Id, CancellationToken.None);
            db.ChangeTracker.Clear();
            var pending = await db.MailDomains.IgnoreQueryFilters().FirstAsync(x => x.Id == domainId, CancellationToken.None);
            return await KeepPendingAsync(pending, report, reservation, ex.Message, ex.ReasonFa, CancellationToken.None);
        }
        catch
        {
            if (remote.Id is not null)
                await stalwart.DeleteDomainAsync(server.ApiBaseUrl, User(server), Password(server), remote.Id, CancellationToken.None);
            throw;
        }

        await NotifySafeAsync(workspaceId,
            NotificationEventData.Create(AlertEvent.MailDomainActivated, ("Domain", domain.Domain)),
            AlertSeverity.Info, ct);
        return new(MailDomainCheckOutcome.Activated, report);
    }

    /// <summary>
    /// Records why a proven claim was not activated. Commits the creation lock's transaction, which
    /// would otherwise roll this write back when it is disposed.
    /// </summary>
    private async Task<MailDomainCheckResult> KeepPendingAsync(
        MailDomain domain, MailDnsReport report, IQuotaReservation reservation, string en, string fa, CancellationToken ct)
    {
        domain.LastError = Clip(MailText.Both(en, fa), 2048);
        await db.SaveChangesAsync(ct);
        await reservation.CommitAsync(ct);
        return new(MailDomainCheckOutcome.Refused, report, en, fa);
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    private async Task NotifyDnsProblemAsync(
        MailDomain domain, MailDnsReport report, MailDnsChecks lost, DateTimeOffset now, CancellationToken ct)
    {
        // Once a day per domain at most: a record that stays broken is still on the page, and the
        // six-hourly pass would otherwise repeat the same message four times a day.
        if (!await dedup.ShouldFireAsync($"mail-dns:{domain.Id}:{now:yyyy-MM-dd}", now, ct)) return;
        var broken = report.Records
            .Where(r => lost.HasFlag(r.Check) && r.Verdict is MailDnsVerdict.Missing or MailDnsVerdict.Wrong)
            .ToList();
        await NotifySafeAsync(domain.WorkspaceId,
            NotificationEventData.Create(AlertEvent.MailDomainDnsProblem,
                ("Domain", domain.Domain),
                ("Problems", string.Join("\n", broken.Select(r => $"{r.Type} {r.Name}: {r.Message}"))),
                ("ProblemsFa", string.Join("\n", broken.Select(r => $"{r.Type} {r.Name}: {r.MessageFa}")))),
            AlertSeverity.Warning, ct);
    }

    /// <summary>A notification that cannot be delivered never undoes the work it reports.</summary>
    private async Task NotifySafeAsync(Guid workspaceId, NotificationEventData evt, AlertSeverity severity, CancellationToken ct)
    {
        try { await notifications.NotifyAsync(workspaceId, evt, severity, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Mail notification {Event} for workspace {WorkspaceId} was not delivered.", evt.Type, workspaceId);
        }
    }

    /// <summary>
    /// A name is taken when another workspace owns it (a proven or external row), or when this
    /// workspace already has it in any state. Another workspace's pending claim does not take it:
    /// pending claims block nobody, and the first to prove ownership wins.
    /// </summary>
    private async Task<MailOperationResult?> NameTakenAsync(Guid workspaceId, string name, CancellationToken ct)
    {
        var holders = await db.MailDomains.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Domain == name)
            .Select(x => new { x.WorkspaceId, x.Status })
            .ToListAsync(ct);
        if (holders.Any(h => h.WorkspaceId == workspaceId))
            return Refuse("This workspace already has this mail domain.", "این دامنه‌ی ایمیل از قبل در همین فضای کاری هست.");
        if (holders.Any(h => h.Status != MailResourceStatus.PendingVerification))
            return Refuse("This mail domain is already registered.", "این دامنه‌ی ایمیل قبلاً ثبت شده است.");
        return null;
    }

    private static MailOperationResult Refuse(string en, string fa) => new(false, Error: en, ErrorFa: fa);

    public async Task<MailOperationResult> CreateExternalDomainAsync(
        Guid workspaceId, string name, string providerName, string mxHost, int mxPriority,
        string? spfValue, string? dkimName, string? dkimValue, string? dmarcValue,
        string? imapHost, int? imapPort, string? smtpHost, int? smtpPort,
        string? adminUrl, string? additionalDnsRecords, CancellationToken ct)
    {
        name = NormalizeDomain(name);
        mxHost = NormalizeDomain(mxHost);
        imapHost = NormalizeOptionalHost(imapHost);
        smtpHost = NormalizeOptionalHost(smtpHost);
        providerName = (providerName ?? "").Trim();

        if (!DomainPattern.IsMatch(name)) return new(false, Error: "Enter a valid domain name.");
        if (providerName.Length is < 1 or > 128)
            return new(false, Error: "Enter the external email provider name.");
        if (!DomainPattern.IsMatch(mxHost)) return new(false, Error: "Enter a valid MX hostname.");
        if (mxPriority is < 0 or > 65535) return new(false, Error: "MX priority must be between 0 and 65535.");
        if (!ValidOptionalPort(imapPort) || !ValidOptionalPort(smtpPort))
            return new(false, Error: "IMAP and SMTP ports must be between 1 and 65535.");
        if ((imapHost is not null && !DomainPattern.IsMatch(imapHost)) ||
            (smtpHost is not null && !DomainPattern.IsMatch(smtpHost)))
            return new(false, Error: "Enter valid IMAP and SMTP hostnames.");
        if (!ValidDnsText(spfValue, 2048) || !ValidDnsText(dkimName, 253) ||
            !ValidDnsText(dkimValue, 4096) || !ValidDnsText(dmarcValue, 2048))
            return new(false, Error: "DNS values contain an invalid newline or are too long.");
        if (!ValidMultilineText(additionalDnsRecords, 4096))
            return new(false, Error: "Additional provider DNS records are too long or contain an invalid control character.");
        if (!string.IsNullOrWhiteSpace(dkimName) &&
            !DnsOwnerPattern.IsMatch(dkimName.Trim().TrimEnd('.')))
            return new(false, Error: "Enter a valid DKIM record name, such as selector._domainkey.");
        if (!string.IsNullOrWhiteSpace(adminUrl) &&
            (!Uri.TryCreate(adminUrl.Trim(), UriKind.Absolute, out var portal) || portal.Scheme != "https"))
            return new(false, Error: "The provider portal must be an absolute HTTPS URL.");

        await using var reservation = await quotas.AcquireCreationLockAsync(workspaceId, ct);
        // Same rule as a managed claim. An external domain is not ownership-checked (KI-104), so it
        // occupies the name as soon as it is connected, and pending managed claims elsewhere then
        // cannot activate; that is the gap the known issue records.
        if (await NameTakenAsync(workspaceId, name, ct) is { } taken) return taken;

        var zone = new StringBuilder().AppendLine($"{name}. 3600 IN MX {mxPriority} {mxHost}.");
        AppendTxt(zone, name + ".", spfValue);
        if (!string.IsNullOrWhiteSpace(dkimName) && !string.IsNullOrWhiteSpace(dkimValue))
        {
            var owner = dkimName!.Trim().TrimEnd('.');
            if (!owner.EndsWith(name, StringComparison.OrdinalIgnoreCase)) owner += "." + name;
            AppendTxt(zone, owner + ".", dkimValue);
        }
        AppendTxt(zone, "_dmarc." + name + ".", dmarcValue);
        if (!string.IsNullOrWhiteSpace(additionalDnsRecords))
            zone.AppendLine("; Additional records supplied by the external provider")
                .AppendLine(additionalDnsRecords.Trim());
        if (zone.Length > 8192)
            return new(false, Error: "The combined provider DNS instructions are too long.");

        var row = new MailDomain
        {
            WorkspaceId = workspaceId,
            Mode = MailDomainMode.External,
            Domain = name,
            ExternalProviderName = providerName,
            ExternalAdminUrl = string.IsNullOrWhiteSpace(adminUrl) ? null : adminUrl.Trim(),
            ExternalImapHost = imapHost,
            ExternalImapPort = imapHost is null ? null : imapPort ?? 993,
            ExternalSmtpHost = smtpHost,
            ExternalSmtpPort = smtpHost is null ? null : smtpPort ?? 465,
            DnsZone = zone.ToString().TrimEnd(),
            Status = MailResourceStatus.Ready,
            RatePerHourMinor = 0
        };
        db.MailDomains.Add(row);
        // A third-party domain has a zero Harbora rate, but still passes the same funded-account
        // gate as every other resource. Zero balance must not become a back door around tenancy.
        await creationBilling.SaveAsync(workspaceId,
            [new(BilledResourceType.MailDomain, row.Id, name, null, ServerId: null, 0)], ct);
        await reservation.CommitAsync(ct);
        return new(true);
    }

    public async Task<MailOperationResult> CreateMailboxAsync(
        Guid workspaceId, Guid domainId, string localPart, string displayName, long quotaMb, CancellationToken ct)
    {
        localPart = localPart.Trim().ToLowerInvariant();
        if (!LocalPattern.IsMatch(localPart)) return new(false, Error: "Enter a valid mailbox name.");
        await using var reservation = await quotas.AcquireCreationLockAsync(workspaceId, ct);
        var domain = await db.MailDomains.FirstOrDefaultAsync(
            d => d.Id == domainId && d.WorkspaceId == workspaceId && d.Status == MailResourceStatus.Ready, ct);
        if (domain?.Mode == MailDomainMode.External)
            return new(false, Error: "Mailboxes for an external provider must be created in that provider's portal.");
        if (domain?.ProviderObjectId is null) return new(false, Error: "Mail domain not found or not ready.");
        var server = await ReadyServerAsync(ct);
        if (server is null) return new(false, Error: "The platform mail server is not ready.");
        if (server.MailboxRatePerHourMinor is not { } rate)
            return new(false, Error: "The provider has not priced mailboxes.");
        if (await db.MailMailboxes.AnyAsync(m => m.MailDomainId == domainId && m.LocalPart == localPart, ct))
            return new(false, Error: "This mailbox already exists.");
        var count = await db.MailMailboxes.CountAsync(x => x.WorkspaceId == workspaceId, ct);
        if (server.MaxMailboxesPerWorkspace > 0 && count >= server.MaxMailboxesPerWorkspace)
            return new(false, Error: $"This workspace has reached its {server.MaxMailboxesPerWorkspace} mailbox limit.");

        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        var quotaBytes = quotaMb <= 0 ? 0 : checked(quotaMb * 1024 * 1024);
        var remote = await stalwart.CreateMailboxAsync(
            server.ApiBaseUrl, User(server), Password(server), domain.ProviderObjectId,
            localPart, password, displayName.Trim(), quotaBytes, ct);
        if (!remote.Succeeded) return new(false, Error: remote.Error);

        var row = new MailMailbox
        {
            WorkspaceId = workspaceId, MailDomainId = domain.Id, LocalPart = localPart,
            DisplayName = displayName.Trim(), ProviderObjectId = remote.Id,
            Status = MailResourceStatus.Ready, RatePerHourMinor = rate, QuotaBytes = quotaBytes
        };
        db.MailMailboxes.Add(row);
        try
        {
            await creationBilling.SaveAsync(workspaceId,
                [new(BilledResourceType.Mailbox, row.Id, localPart + "@" + domain.Domain, null, ServerId: null, rate)], ct);
            await reservation.CommitAsync(ct);
            return new(true, Secret: password);
        }
        catch
        {
            if (remote.Id is not null)
                await stalwart.DeleteMailboxAsync(server.ApiBaseUrl, User(server), Password(server), remote.Id, CancellationToken.None);
            throw;
        }
    }

    public async Task<MailOperationResult> ResetMailboxPasswordAsync(
        Guid workspaceId, Guid mailboxId, CancellationToken ct)
    {
        var mailbox = await db.MailMailboxes.Include(x => x.MailDomain)
            .FirstOrDefaultAsync(x => x.Id == mailboxId && x.WorkspaceId == workspaceId, ct);
        if (mailbox?.ProviderObjectId is null) return new(false, Error: "Mailbox not found or not ready.");
        var server = await ReadyServerAsync(ct);
        if (server is null) return new(false, Error: "The platform mail server is not ready.");
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        var remote = await stalwart.ResetMailboxPasswordAsync(
            server.ApiBaseUrl, User(server), Password(server), mailbox.ProviderObjectId, password, ct);
        return remote.Succeeded ? new(true, Secret: password) : new(false, Error: remote.Error);
    }

    public async Task<MailOperationResult> DeleteMailboxAsync(
        Guid workspaceId, Guid mailboxId, CancellationToken ct)
    {
        var mailbox = await db.MailMailboxes.FirstOrDefaultAsync(
            x => x.Id == mailboxId && x.WorkspaceId == workspaceId, ct);
        if (mailbox is null) return new(false, Error: "Mailbox not found.");
        var server = await ReadyServerAsync(ct);
        if (server is null) return new(false, Error: "The platform mail server is not ready.");
        if (mailbox.ProviderObjectId is not null)
        {
            var remote = await stalwart.DeleteMailboxAsync(
                server.ApiBaseUrl, User(server), Password(server), mailbox.ProviderObjectId, ct);
            if (!remote.Succeeded) return new(false, Error: remote.Error);
        }
        db.MailMailboxes.Remove(mailbox);
        await db.SaveChangesAsync(ct);
        return new(true);
    }

    public async Task<MailOperationResult> DeleteDomainAsync(
        Guid workspaceId, Guid domainId, string confirmation, CancellationToken ct)
    {
        var domain = await db.MailDomains.Include(x => x.Mailboxes).FirstOrDefaultAsync(
            x => x.Id == domainId && x.WorkspaceId == workspaceId, ct);
        if (domain is null) return new(false, Error: "Mail domain not found.");
        if (!string.Equals(domain.Domain, confirmation.Trim(), StringComparison.OrdinalIgnoreCase))
            return new(false, Error: "Type the full domain name to confirm deletion.");
        if (domain.Mailboxes.Count > 0)
            return new(false, Error: "Delete every mailbox on this domain first.");
        // An external domain, or a managed claim that never proved ownership, has nothing in Stalwart.
        if (domain.Mode == MailDomainMode.External || domain.ProviderObjectId is null)
        {
            db.MailDomains.Remove(domain);
            await db.SaveChangesAsync(ct);
            return new(true);
        }
        var server = await ReadyServerAsync(ct);
        if (server is null) return new(false, Error: "The platform mail server is not ready.");
        if (domain.ProviderObjectId is not null)
        {
            var remote = await stalwart.DeleteDomainAsync(
                server.ApiBaseUrl, User(server), Password(server), domain.ProviderObjectId, ct);
            if (!remote.Succeeded) return new(false, Error: remote.Error);
        }
        db.MailDomains.Remove(domain);
        await db.SaveChangesAsync(ct);
        return new(true);
    }

    public async Task<MailOperationResult> RefreshDnsAsync(
        Guid workspaceId, Guid domainId, CancellationToken ct)
    {
        var domain = await db.MailDomains.FirstOrDefaultAsync(
            x => x.Id == domainId && x.WorkspaceId == workspaceId, ct);
        if (domain?.Mode == MailDomainMode.External)
            return new(false, Error: "External DNS records are supplied by the selected provider; reconnect the domain to change them.");
        if (domain?.ProviderObjectId is null) return new(false, Error: "Mail domain not found or not ready.");
        var server = await ReadyServerAsync(ct);
        if (server is null) return new(false, Error: "The platform mail server is not ready.");
        var dns = await stalwart.GetDomainDnsAsync(
            server.ApiBaseUrl, User(server), Password(server), domain.ProviderObjectId, ct);
        if (!dns.Succeeded) return new(false, Error: dns.Error);
        domain.DnsZone = dns.Zone;
        await db.SaveChangesAsync(ct);
        return new(true);
    }

    private Task<MailServer?> ReadyServerAsync(CancellationToken ct) =>
        db.MailServers.IgnoreQueryFilters().FirstOrDefaultAsync(
            x => x.IsActive && x.Status == MailServerStatus.Ready, ct);
    private string User(MailServer server) => protector.Unprotect(server.EncryptedAdminUser);
    private string Password(MailServer server) => protector.Unprotect(server.EncryptedAdminPassword);

    private static string NormalizeDomain(string? value) =>
        (value ?? "").Trim().TrimEnd('.').ToLowerInvariant();
    private static string? NormalizeOptionalHost(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : NormalizeDomain(value);
    private static bool ValidOptionalPort(int? value) => value is null or >= 1 and <= 65535;
    private static bool ValidDnsText(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) || (value.Length <= max && !value.Contains('\r') && !value.Contains('\n'));
    private static bool ValidMultilineText(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) || (value.Length <= max && value.All(c => c is '\r' or '\n' or '\t' || !char.IsControl(c)));
    private static void AppendTxt(StringBuilder zone, string owner, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        zone.Append(owner).Append(" 3600 IN TXT \"")
            .Append(value.Trim().Replace("\\", "\\\\").Replace("\"", "\\\""))
            .AppendLine("\"");
    }

    /// <summary>
    /// Mail ports are published straight from the container everywhere. On a remote server Stalwart
    /// also owns 443 and 8080, as before. On the panel's own host Traefik owns 443 and passes the mail
    /// host's HTTPS through (<see cref="MailIngress"/>), and 8080 is published only while it is needed:
    /// during setup, because Stalwart's wizard must be reached directly and not through a proxy, or
    /// when the operator chose a management URL that goes through the host rather than the mail
    /// network.
    /// </summary>
    internal static DockerRunRequest ContainerRequest(MailServer row, string? recoveryAdmin, bool isLocal)
    {
        var env = new Dictionary<string, string>
        {
            // JMAP/OAuth discovery must advertise the address used by mail clients. ApiBaseUrl may
            // be an origin-only bootstrap URL and must never leak into public discovery documents.
            ["STALWART_PUBLIC_URL"] = "https://" + row.PublicHostname
        };
        if (!string.IsNullOrEmpty(recoveryAdmin)) env["STALWART_RECOVERY_ADMIN"] = recoveryAdmin;

        var ports = new Dictionary<int, int> { [25] = 25, [465] = 465, [587] = 587, [993] = 993 };
        int? management = 8080;
        if (isLocal)
        {
            var reachedOverNetwork = Uri.TryCreate(row.ApiBaseUrl, UriKind.Absolute, out var api)
                && string.Equals(api.Host, row.ContainerName, StringComparison.OrdinalIgnoreCase);
            if (recoveryAdmin is null && reachedOverNetwork) management = null;
        }
        else
        {
            ports[443] = 443;
        }

        return new DockerRunRequest(
            row.Image, row.ContainerName, MailIngress.Network, env,
            new Dictionary<string, string> { ["harbora.platform-service"] = "mail" },
            [
                ("harbora-mail-config", "/etc/stalwart", false),
                ("harbora-mail-data", "/var/lib/stalwart", false)
            ],
            ContainerPort: 8080,
            MemoryLimitBytes: 1024L * 1024 * 1024,
            CpuLimit: 1,
            HealthCheckPath: null,
            PublishToHostPort: management,
            AdditionalPublishedPorts: ports);
    }

    private static Task<string> RunContainerAsync(
        IDockerEngine docker, MailServer row, string? recoveryAdmin, bool isLocal, CancellationToken ct) =>
        docker.RunContainerAsync(ContainerRequest(row, recoveryAdmin, isLocal), ct);
}
