using Harbora.Application.Abstractions;
using Harbora.Data;
using Harbora.Domain.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Harbora.Infrastructure.Mail;

/// <summary>
/// Looks at managed mail domains on their own schedule: a pending claim every
/// <see cref="MailPlatformService.PendingRecheck"/> until its ownership token shows up (and then
/// activates it, so the customer need not come back and press anything), an active domain every
/// <see cref="MailPlatformService.ReadyRecheck"/> for MX, SPF, DKIM and DMARC. It also removes
/// claims that never proved anything (<see cref="MailPlatformService.PendingClaimLifetime"/>).
///
/// <para>
/// Built like <see cref="Monitoring.UptimeChecker"/>: the whole pass is one internal method that a
/// test can call. Each domain is checked in a scope of its own, so one domain's failure (or a
/// change-tracker reset after a refused payment) cannot spoil another's.
/// </para>
/// </summary>
public sealed class MailDomainVerifier(
    IServiceScopeFactory scopeFactory,
    ILogger<MailDomainVerifier> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    /// <summary>At most this many domains per pass, oldest check first; the rest wait a minute.</summary>
    internal const int BatchSize = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(StartupDelay, stoppingToken); } catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(Tick);
        do
        {
            try { await RunAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Mail domain verification pass failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One pass. Returns how many domains were checked.</summary>
    internal async Task<int> RunAsync(CancellationToken ct)
    {
        List<(Guid Id, Guid WorkspaceId)> due;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HarboraDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            var removed = await scope.ServiceProvider.GetRequiredService<MailPlatformService>()
                .RemoveExpiredClaimsAsync(ct);
            if (removed > 0) logger.LogInformation("Removed {Count} unproven mail domain claims.", removed);

            var now = clock.UtcNow;
            // Every tenant at once, so the filter is ignored and the workspace is carried explicitly.
            // A suspended, archived or deleted workspace is left alone: activating would charge it,
            // and telling it about DNS is noise while its mail is not what it is dealing with.
            var rows = await (
                    from d in db.MailDomains.IgnoreQueryFilters().AsNoTracking()
                    join w in db.Workspaces.IgnoreQueryFilters().AsNoTracking() on d.WorkspaceId equals w.Id
                    where d.Mode == MailDomainMode.Managed
                          && (d.Status == MailResourceStatus.PendingVerification || d.Status == MailResourceStatus.Ready)
                          && (d.NextDnsCheckAt == null || d.NextDnsCheckAt <= now)
                          && !w.IsSuspended && w.ArchivedAt == null && w.DeletedAt == null
                    select new { d.Id, d.WorkspaceId, d.NextDnsCheckAt })
                .ToListAsync(ct);
            due = rows
                .OrderBy(x => x.NextDnsCheckAt ?? DateTimeOffset.MinValue)
                .Take(BatchSize)
                .Select(x => (x.Id, x.WorkspaceId))
                .ToList();
        }

        foreach (var (id, workspaceId) in due)
        {
            ct.ThrowIfCancellationRequested();
            using var scope = scopeFactory.CreateScope();
            try
            {
                var result = await scope.ServiceProvider.GetRequiredService<MailPlatformService>()
                    .CheckDomainAsync(workspaceId, id, ct);
                if (result.Outcome == MailDomainCheckOutcome.Activated)
                    logger.LogInformation("Mail domain {DomainId} proved ownership and was activated.", id);
                else if (result.Outcome == MailDomainCheckOutcome.Refused)
                    logger.LogWarning("Mail domain {DomainId} could not be activated: {Reason}", id, result.Error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Checking mail domain {DomainId} failed.", id);
            }
        }
        return due.Count;
    }
}
