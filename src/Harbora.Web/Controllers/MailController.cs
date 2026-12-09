using Harbora.Application.Abstractions;
using Harbora.Data;
using Harbora.Domain.Authorization;
using Harbora.Infrastructure.Billing;
using Harbora.Infrastructure.Mail;
using Harbora.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Harbora.Web.Controllers;

[Authorize]
[Route("mail")]
public sealed class MailController(
    HarboraDbContext db,
    MailPlatformService mail,
    ICurrentUser currentUser,
    IAuthorizationService authorization,
    IOptions<BillingOptions> billing) : Controller
{
    private Guid WorkspaceId => currentUser.WorkspaceId ?? Guid.Empty;
    private bool IsFa => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fa";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["Title"] = IsFa ? "ایمیل" : "Email";
        var canManage = (await authorization.AuthorizeAsync(User, Capabilities.PlatformManage)).Succeeded;
        var server = await db.MailServers.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.IsActive, ct);
        var origin = server is null ? null : await db.Servers.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == server.ServerId).Select(x => new { x.Hostname, x.IsLocal }).FirstOrDefaultAsync(ct);
        IReadOnlyList<MailServerCheckLine>? checks = null;
        if (canManage && TempData["MailServerChecks"] is string stored)
        {
            try { checks = System.Text.Json.JsonSerializer.Deserialize<List<MailServerCheckLine>>(stored); }
            catch (System.Text.Json.JsonException) { checks = null; }
        }
        return View(new MailPageViewModel
        {
            Server = server,
            MailOriginHost = origin?.Hostname,
            ServerIsLocal = origin?.IsLocal ?? false,
            ServerChecks = checks,
            Domains = await db.MailDomains.Include(x => x.Mailboxes)
                .Where(x => x.WorkspaceId == WorkspaceId)
                .OrderBy(x => x.Domain).ToListAsync(ct),
            AvailableServers = canManage
                ? await db.Servers.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct)
                : [],
            CanManagePlatform = canManage,
            Currency = billing.Value.CurrencyOrDefault
        });
    }

    [HttpPost("server")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.PlatformManage)]
    public async Task<IActionResult> Provision(
        Guid serverId, string hostname, string? apiBaseUrl, string? image,
        string? adminUser, string? adminPassword, string? domainRate,
        string? mailboxRate, int maxDomains, int maxMailboxes, CancellationToken ct)
    {
        if (!Harbora.Web.Infrastructure.MinorUnits.TryParseRate(domainRate, out var domainMinor)
            || !Harbora.Web.Infrastructure.MinorUnits.TryParseRate(mailboxRate, out var mailboxMinor))
        {
            TempData["Error"] = IsFa ? "قیمت‌ها باید عدد معتبر باشند." : "Hourly prices must be valid numbers.";
            return RedirectToAction(nameof(Index));
        }

        var result = await mail.ProvisionAsync(
            serverId, hostname, apiBaseUrl ?? "", image ?? "", adminUser ?? "admin", adminPassword,
            domainMinor, mailboxMinor, maxDomains, maxMailboxes, ct);
        TempData[result.Ok ? "Message" : "Error"] = result.Ok
            ? (IsFa ? "میل‌سرور ساخته شد. پس از آماده‌شدن، اتصال را آزمایش کنید." : "Mail server provisioned. Test it after startup.")
            : Err(result);
        if (result.Secret is not null) TempData["MailAdminSecret"] = result.Secret;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("server/{id:guid}/activate")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.PlatformManage)]
    public async Task<IActionResult> Activate(
        Guid id, string permanentUser, string permanentPassword, CancellationToken ct)
    {
        var result = await mail.CompleteSetupAsync(id, permanentUser, permanentPassword, ct);
        TempData[result.Ok ? "Message" : "Error"] = result.Ok
            ? (IsFa ? "اتصال مدیریتی برقرار است؛ سرویس ایمیل آماده شد." : "Management connection works; email is ready.")
            : result.Error;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("server/{id:guid}/offer")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.PlatformManage)]
    public async Task<IActionResult> UpdateOffer(
        Guid id, string? domainRate, string? mailboxRate,
        int maxDomains, int maxMailboxes, CancellationToken ct)
    {
        if (!Harbora.Web.Infrastructure.MinorUnits.TryParseRate(domainRate, out var domainMinor)
            || !Harbora.Web.Infrastructure.MinorUnits.TryParseRate(mailboxRate, out var mailboxMinor))
        {
            TempData["Error"] = IsFa ? "قیمت‌ها باید عدد معتبر باشند." : "Hourly prices must be valid numbers.";
            return RedirectToAction(nameof(Index));
        }
        var result = await mail.UpdateOfferAsync(id, domainMinor, mailboxMinor, maxDomains, maxMailboxes, ct);
        TempData[result.Ok ? "Message" : "Error"] = result.Ok
            ? (IsFa ? "قیمت و محدودیت‌های سرویس ایمیل به‌روزرسانی شد؛ قیمت منابع قبلی ثابت می‌ماند." : "Email prices and limits updated; existing resource prices remain unchanged.")
            : result.Error;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("domains")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.DatabasesManage)]
    public async Task<IActionResult> CreateDomain(string domain, CancellationToken ct)
    {
        try
        {
            var result = await mail.CreateDomainAsync(WorkspaceId, domain, ct);
            TempData[result.Ok ? "Message" : "Error"] = result.Ok
                ? (IsFa
                    ? "دامنه اضافه شد. رکورد TXT پایین را در DNS دامنه بگذار تا مالکیتت ثابت شود؛ به‌محض دیده شدن، دامنه فعال می‌شود و هزینه‌اش از همان موقع شروع می‌شود."
                    : "Domain added. Publish the TXT record below to prove it is yours; it is activated, and its charge starts, as soon as the record is seen.")
                : Err(result);
        }
        catch (CreationPaymentRequiredException ex)
        {
            TempData["Error"] = IsFa ? ex.ReasonFa : ex.Message;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("domains/external")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.DatabasesManage)]
    public async Task<IActionResult> ConnectExternalDomain(
        string domain, string providerName, string mxHost, int mxPriority,
        string? spfValue, string? dkimName, string? dkimValue, string? dmarcValue,
        string? imapHost, int? imapPort, string? smtpHost, int? smtpPort,
        string? adminUrl, string? additionalDnsRecords, CancellationToken ct)
    {
        try
        {
            var result = await mail.CreateExternalDomainAsync(
                WorkspaceId, domain, providerName, mxHost, mxPriority, spfValue, dkimName,
                dkimValue, dmarcValue, imapHost, imapPort, smtpHost, smtpPort, adminUrl,
                additionalDnsRecords, ct);
            TempData[result.Ok ? "Message" : "Error"] = result.Ok
                ? (IsFa ? "دامنه به سرویس ایمیل ثالث متصل شد؛ رکوردهای زیر را در DNS ثبت کنید."
                    : "External email domain connected; publish the DNS records below.")
                : Err(result);
        }
        catch (CreationPaymentRequiredException ex)
        {
            TempData["Error"] = IsFa ? ex.ReasonFa : ex.Message;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("domains/{domainId:guid}/mailboxes")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.DatabasesManage)]
    public async Task<IActionResult> CreateMailbox(
        Guid domainId, string localPart, string? displayName, long quotaMb, CancellationToken ct)
    {
        try
        {
            var result = await mail.CreateMailboxAsync(
                WorkspaceId, domainId, localPart, displayName ?? "", quotaMb, ct);
            TempData[result.Ok ? "Message" : "Error"] = result.Ok
                ? (IsFa ? "صندوق ایمیل ساخته شد؛ رمز فقط همین یک‌بار نمایش داده می‌شود." : "Mailbox created; its password is shown only once.")
                : result.Error;
            if (result.Secret is not null) TempData["MailboxSecret"] = result.Secret;
        }
        catch (CreationPaymentRequiredException ex)
        {
            TempData["Error"] = IsFa ? ex.ReasonFa : ex.Message;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("mailboxes/{id:guid}/password")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.DatabasesManage)]
    public async Task<IActionResult> ResetPassword(Guid id, CancellationToken ct)
    {
        var result = await mail.ResetMailboxPasswordAsync(WorkspaceId, id, ct);
        TempData[result.Ok ? "Message" : "Error"] = result.Ok
            ? (IsFa ? "رمز صندوق تغییر کرد و فقط همین یک‌بار نمایش داده می‌شود." : "Mailbox password reset and shown only once.")
            : result.Error;
        if (result.Secret is not null) TempData["MailboxSecret"] = result.Secret;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("mailboxes/{id:guid}/delete")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.DatabasesManage)]
    public async Task<IActionResult> DeleteMailbox(Guid id, CancellationToken ct)
    {
        var result = await mail.DeleteMailboxAsync(WorkspaceId, id, ct);
        TempData[result.Ok ? "Message" : "Error"] = result.Ok
            ? (IsFa ? "صندوق حذف شد و هزینه ساعتی آن متوقف شد." : "Mailbox deleted and its hourly charge stopped.")
            : result.Error;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("domains/{id:guid}/delete")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.DatabasesManage)]
    public async Task<IActionResult> DeleteDomain(Guid id, string confirmation, CancellationToken ct)
    {
        var result = await mail.DeleteDomainAsync(WorkspaceId, id, confirmation, ct);
        TempData[result.Ok ? "Message" : "Error"] = result.Ok
            ? (IsFa ? "دامنه ایمیل حذف شد و هزینه ساعتی آن متوقف شد." : "Mail domain deleted and its hourly charge stopped.")
            : result.Error;
        return RedirectToAction(nameof(Index));
    }

    /// <summary>"Check now": the same check the background verifier runs, on demand.</summary>
    [HttpPost("domains/{id:guid}/verify")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.DatabasesManage)]
    public async Task<IActionResult> Verify(Guid id, CancellationToken ct)
    {
        var result = await mail.CheckDomainAsync(WorkspaceId, id, ct);
        switch (result.Outcome)
        {
            case MailDomainCheckOutcome.Activated:
                TempData["Message"] = IsFa
                    ? "مالکیت ثابت شد و دامنه فعال است. حالا صندوق بساز و رکوردهای ایمیل پایین را اضافه کن."
                    : "Ownership is proven and the domain is active. Create mailboxes, then add the mail records below.";
                break;
            case MailDomainCheckOutcome.StillPending:
                TempData["Error"] = IsFa
                    ? "رکورد TXT مالکیت هنوز دیده نمی‌شود. جزئیات زیر دامنه آمده؛ ثبت رکورد جدید ممکن است چند دقیقه طول بکشد."
                    : "The ownership TXT record is not visible yet. Details are under the domain; a new record can take a few minutes to appear.";
                break;
            case MailDomainCheckOutcome.Checked:
                TempData["Message"] = IsFa ? "رکوردهای DNS بررسی شد؛ نتیجه زیر دامنه آمده." : "DNS checked; the results are under the domain.";
                break;
            case MailDomainCheckOutcome.NotFound:
                TempData["Error"] = IsFa ? "دامنه‌ی ایمیل پیدا نشد." : "Mail domain not found.";
                break;
            default:
                TempData["Error"] = IsFa ? result.ErrorFa ?? result.Error : result.Error;
                break;
        }
        return RedirectToAction(nameof(Index));
    }

    /// <summary>The operator's on-demand look at the mail server: DNS, reverse DNS, ports.</summary>
    [HttpPost("server/{id:guid}/check")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.PlatformManage)]
    public async Task<IActionResult> CheckServer(Guid id, [FromServices] MailServerChecks checks, CancellationToken ct)
    {
        var server = await db.MailServers.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (server is null) return NotFound();
        var isLocal = await db.Servers.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == server.ServerId).Select(x => x.IsLocal).FirstOrDefaultAsync(ct);
        var lines = await checks.RunAsync(server, isLocal, ct);
        // Only the reader's language travels: TempData is a cookie and both would roughly double it.
        TempData["MailServerChecks"] = System.Text.Json.JsonSerializer.Serialize(
            lines.Select(l => new MailServerCheckLine(l.Name, l.Ok, IsFa ? l.DetailFa : l.Detail)).ToList());
        return RedirectToAction(nameof(Index));
    }

    private string? Err(MailOperationResult result) => IsFa && result.ErrorFa is not null ? result.ErrorFa : result.Error;

    [HttpPost("domains/{id:guid}/dns")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Capabilities.DatabasesManage)]
    public async Task<IActionResult> RefreshDns(Guid id, CancellationToken ct)
    {
        var result = await mail.RefreshDnsAsync(WorkspaceId, id, ct);
        TempData[result.Ok ? "Message" : "Error"] = result.Ok
            ? (IsFa ? "رکوردهای DNS و DKIM از میل‌سرور به‌روز شد." : "DNS and DKIM records refreshed from the mail server.")
            : result.Error;
        return RedirectToAction(nameof(Index));
    }
}
