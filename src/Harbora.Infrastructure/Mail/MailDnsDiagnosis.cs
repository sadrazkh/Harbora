using System.Net;
using Harbora.Application.Abstractions;
using Harbora.Domain.Mail;

namespace Harbora.Infrastructure.Mail;

public enum MailDnsVerdict
{
    Ok = 0,
    Missing = 1,
    Wrong = 2,
    /// <summary>The lookup did not answer. Never counted as missing, never counted as fine.</summary>
    NotChecked = 3
}

/// <summary>One record the customer must (or should) publish, and what was found for it.</summary>
public sealed record MailDnsRecordCheck(
    MailDnsChecks Check,
    string Type,
    string Name,
    string Expected,
    bool Required,
    MailDnsVerdict Verdict,
    string? Found,
    string Message,
    string MessageFa);

public sealed record MailDnsReport(IReadOnlyList<MailDnsRecordCheck> Records)
{
    /// <summary>A check passes when it has at least one record and every one of them is Ok.</summary>
    public MailDnsChecks Passed => Records
        .GroupBy(r => r.Check)
        .Where(g => g.All(r => r.Verdict == MailDnsVerdict.Ok))
        .Aggregate(MailDnsChecks.None, (all, g) => all | g.Key);

    public bool OwnershipProven => Passed.HasFlag(MailDnsChecks.Ownership);
    public bool MailFlows => (Passed & MailDnsChecks.MailFlow) == MailDnsChecks.MailFlow;
    public bool AnyNotChecked => Records.Any(r => r.Verdict == MailDnsVerdict.NotChecked);
}

/// <summary>What a domain should publish. Built from the domain row, the server and Stalwart's zone.</summary>
public sealed record MailDnsExpectation(
    string Domain,
    string? VerificationToken,
    string MailHost,
    IReadOnlyList<ZoneRecord> Zone,
    bool CheckOwnership,
    bool CheckMail)
{
    public const string OwnershipLabel = "_harbora-verify";
    public const int MxPreference = 10;

    public string OwnershipName => $"{OwnershipLabel}.{Domain}";
    public string OwnershipValue => $"harbora-verify={VerificationToken}";
    public string DmarcName => $"_dmarc.{Domain}";

    public IReadOnlyList<ZoneRecord> DkimRecords => Zone
        .Where(r => r.Type == "TXT" && r.Name.EndsWith("._domainkey." + Domain, StringComparison.Ordinal))
        .ToList();

    /// <summary>Stalwart's suggestion when its zone has one; otherwise the same default it writes.</summary>
    public string SpfValue => Zone
        .Where(r => r.Type == "TXT" && r.Name == Domain && r.Value.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase))
        .Select(r => r.Value).FirstOrDefault() ?? "v=spf1 mx -all";

    public string DmarcValue => Zone
        .Where(r => r.Type == "TXT" && r.Name == DmarcName)
        .Select(r => r.Value).FirstOrDefault() ?? $"v=DMARC1; p=quarantine; rua=mailto:postmaster@{Domain}";

    /// <summary>The records to show the customer, in the order the diagnosis checks them.</summary>
    public IReadOnlyList<MailDnsExpectedRecord> ExpectedRecords()
    {
        var records = new List<MailDnsExpectedRecord>();
        if (CheckOwnership) records.Add(new(MailDnsChecks.Ownership, "TXT", OwnershipName, OwnershipValue, true));
        if (!CheckMail) return records;
        records.Add(new(MailDnsChecks.Mx, "MX", Domain, $"{MxPreference} {MailHost}", true));
        records.Add(new(MailDnsChecks.Spf, "TXT", Domain, SpfValue, true));
        records.AddRange(DkimRecords.Select(r => new MailDnsExpectedRecord(MailDnsChecks.Dkim, "TXT", r.Name, r.Value, true)));
        records.Add(new(MailDnsChecks.Dmarc, "TXT", DmarcName, DmarcValue, false));
        return records;
    }
}

/// <summary>One record to publish. <c>Required</c> is false for DMARC, which is recommended only.</summary>
public sealed record MailDnsExpectedRecord(MailDnsChecks Check, string Type, string Name, string Value, bool Required);

/// <summary>The raw answers gathered for one expectation; null where the question was not asked.</summary>
public sealed record MailDnsProbe(
    DnsAnswer<string>? Ownership,
    DnsAnswer<DnsMxRecord>? Mx,
    DnsAnswer<string>? ApexTxt,
    DnsAnswer<string>? Dmarc,
    IReadOnlyDictionary<string, DnsAnswer<string>> Dkim,
    DnsAnswer<string>? MailHostAddresses);

/// <summary>
/// Turns DNS answers into one verdict per record, each with an English and a Persian sentence that
/// says what was found and what to do. Pure, like <see cref="Networking.DomainDiagnosis"/>, so the
/// rules and the wording are tested without a network.
///
/// <para>
/// The rules are deliberately the ones receivers apply, not a style guide: two SPF records are an
/// error because receivers return permerror for them; an SPF record that does not cover this server
/// is wrong even if it is well formed; DMARC is shown and checked but never blocks, because mail is
/// delivered without it. A lookup that did not answer is "not checked" — it never turns a working
/// domain red.
/// </para>
/// </summary>
public static class MailDnsDiagnosis
{
    private const int FoundLimit = 160;

    public static MailDnsReport Diagnose(MailDnsExpectation e, MailDnsProbe probe)
    {
        var records = new List<MailDnsRecordCheck>();
        if (e.CheckOwnership) records.Add(Ownership(e, probe.Ownership));
        if (e.CheckMail)
        {
            records.Add(Mx(e, probe.Mx));
            records.Add(Spf(e, probe.ApexTxt, probe.MailHostAddresses));
            records.AddRange(Dkim(e, probe.Dkim));
            records.Add(Dmarc(e, probe.Dmarc));
        }
        return new MailDnsReport(records);
    }

    private static MailDnsRecordCheck Ownership(MailDnsExpectation e, DnsAnswer<string>? answer)
    {
        MailDnsRecordCheck Make(MailDnsVerdict v, string? found, string en, string fa) =>
            new(MailDnsChecks.Ownership, "TXT", e.OwnershipName, e.OwnershipValue, true, v, Clip(found), en, fa);

        if (NotAnswered(answer, out var error)) return NotChecked(Make, error);
        if (answer!.Values.Any(v => string.Equals(v.Trim(), e.OwnershipValue, StringComparison.Ordinal)))
            return Make(MailDnsVerdict.Ok, e.OwnershipValue,
                "Ownership is proven.",
                "مالکیت دامنه ثابت شد.");
        if (answer.Values.Count == 0)
            return Make(MailDnsVerdict.Missing, null,
                $"There is no TXT record at {e.OwnershipName} yet. Add it with the value shown; a new record can take a few minutes to appear.",
                $"هنوز رکورد TXT در {e.OwnershipName} پیدا نشد. آن را با مقدار نشان‌داده‌شده اضافه کن؛ ممکن است چند دقیقه طول بکشد تا دیده شود.");
        var found = string.Join(" | ", answer.Values);
        return Make(MailDnsVerdict.Wrong, found,
            $"{e.OwnershipName} has a TXT record, but not this workspace's token. Found: {Clip(found)}",
            $"در {e.OwnershipName} رکورد TXT هست، ولی مقدارش مال این فضای کاری نیست. مقدار پیدا شده: {Clip(found)}");
    }

    private static MailDnsRecordCheck Mx(MailDnsExpectation e, DnsAnswer<DnsMxRecord>? answer)
    {
        var expected = $"{MailDnsExpectation.MxPreference} {e.MailHost}";
        MailDnsRecordCheck Make(MailDnsVerdict v, string? found, string en, string fa) =>
            new(MailDnsChecks.Mx, "MX", e.Domain, expected, true, v, Clip(found), en, fa);

        if (NotAnswered(answer, out var error)) return NotChecked(Make, error);
        if (answer!.Values.Count == 0)
            return Make(MailDnsVerdict.Missing, null,
                $"{e.Domain} has no MX record. Add MX {expected} so other servers deliver its mail here.",
                $"{e.Domain} رکورد MX ندارد. رکورد MX با مقدار {expected} اضافه کن تا سرورهای دیگر ایمیل‌هایش را اینجا تحویل دهند.");

        var found = string.Join(", ", answer.Values.OrderBy(r => r.Preference).Select(r => $"{r.Preference} {r.Host}"));
        // Senders try the lowest preference first; this server must be among those.
        var best = answer.Values.Min(r => r.Preference);
        if (answer.Values.Any(r => r.Preference == best && r.Host == e.MailHost))
            return Make(MailDnsVerdict.Ok, found,
                $"Mail for {e.Domain} is delivered to {e.MailHost}.",
                $"ایمیل‌های {e.Domain} به {e.MailHost} تحویل داده می‌شود.");
        return Make(MailDnsVerdict.Wrong, found,
            $"Mail for {e.Domain} goes to {Clip(found)} first, not {e.MailHost}. Make {e.MailHost} the MX record; remove the old ones once your mailboxes here are ready.",
            $"ایمیل‌های {e.Domain} اول به {Clip(found)} می‌رود، نه {e.MailHost}. رکورد MX را {e.MailHost} کن؛ رکوردهای قبلی را وقتی صندوق‌هایت اینجا آماده شد حذف کن.");
    }

    private static MailDnsRecordCheck Spf(MailDnsExpectation e, DnsAnswer<string>? answer, DnsAnswer<string>? hostAddresses)
    {
        MailDnsRecordCheck Make(MailDnsVerdict v, string? found, string en, string fa) =>
            new(MailDnsChecks.Spf, "TXT", e.Domain, e.SpfValue, true, v, Clip(found), en, fa);

        if (NotAnswered(answer, out var error)) return NotChecked(Make, error);
        var spf = answer!.Values.Where(v => v.Trim().StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase)).ToList();
        if (spf.Count == 0)
            return Make(MailDnsVerdict.Missing, null,
                $"{e.Domain} has no SPF record. Add a TXT record at {e.Domain}: {e.SpfValue}",
                $"{e.Domain} رکورد SPF ندارد. یک رکورد TXT در {e.Domain} با مقدار {e.SpfValue} اضافه کن.");
        if (spf.Count > 1)
            return Make(MailDnsVerdict.Wrong, string.Join(" | ", spf),
                $"{e.Domain} has {spf.Count} SPF records, which receivers treat as an error. Merge them into one record.",
                $"{e.Domain} {spf.Count} رکورد SPF دارد و گیرنده‌ها این را خطا حساب می‌کنند. همه را در یک رکورد ادغام کن.");

        var record = spf[0].Trim();
        var terms = record.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(t => t.ToLowerInvariant()).ToList();
        if (terms.Any(t => t is "+all" or "all"))
            return Make(MailDnsVerdict.Wrong, record,
                $"The SPF record ends in +all, which lets anyone send as {e.Domain}. Use -all or ~all.",
                $"رکورد SPF با +all تمام می‌شود و به هر کسی اجازه می‌دهد از طرف {e.Domain} ایمیل بفرستد. به‌جایش -all یا ~all بگذار.");

        var addresses = hostAddresses?.Outcome == DnsLookupOutcome.Answered ? hostAddresses.Values : [];
        if (terms.Any(t => Authorises(t, e, addresses)))
            return Make(MailDnsVerdict.Ok, record,
                "SPF allows this server to send for the domain.",
                "SPF به این سرور اجازه‌ی ارسال از طرف دامنه را می‌دهد.");
        return Make(MailDnsVerdict.Wrong, record,
            "The SPF record does not include this server. Add \"mx\" to it, before its final \"all\".",
            "رکورد SPF این سرور را شامل نمی‌شود. «mx» را قبل از «all» آخرش اضافه کن.");
    }

    /// <summary>
    /// Whether one SPF term lets this server send. Only a pass qualifier counts. <c>include:</c> and
    /// <c>redirect=</c> are not followed — they belong to other providers and would need a recursive
    /// SPF evaluation — so a record that reaches this server only through them is reported, with
    /// the one-word fix.
    /// </summary>
    private static bool Authorises(string term, MailDnsExpectation e, IReadOnlyList<string> addresses)
    {
        if (term.Length > 0 && term[0] is '-' or '~' or '?') return false;
        if (term.StartsWith('+')) term = term[1..];
        if (term == "mx" || term == "mx:" + e.Domain) return true;
        if (term == "a:" + e.MailHost) return true;
        if (term.StartsWith("ip4:", StringComparison.Ordinal) || term.StartsWith("ip6:", StringComparison.Ordinal))
        {
            var value = term[4..];
            foreach (var address in addresses)
            {
                if (!IPAddress.TryParse(address, out var ip)) continue;
                if (value.Contains('/'))
                {
                    if (IPNetwork.TryParse(value, out var network) && network.Contains(ip)) return true;
                }
                else if (IPAddress.TryParse(value, out var exact) && exact.Equals(ip)) return true;
            }
        }
        return false;
    }

    private static IEnumerable<MailDnsRecordCheck> Dkim(MailDnsExpectation e, IReadOnlyDictionary<string, DnsAnswer<string>> answers)
    {
        if (e.DkimRecords.Count == 0)
        {
            yield return new(MailDnsChecks.Dkim, "TXT", $"*._domainkey.{e.Domain}", "", true, MailDnsVerdict.NotChecked, null,
                "The DKIM key has not been read from the mail server yet. Press \"Refresh DNS\".",
                "کلید DKIM هنوز از سرور ایمیل خوانده نشده. دکمه‌ی «به‌روزرسانی DNS» را بزن.");
            yield break;
        }

        foreach (var expected in e.DkimRecords)
        {
            MailDnsRecordCheck Make(MailDnsVerdict v, string? found, string en, string fa) =>
                new(MailDnsChecks.Dkim, "TXT", expected.Name, expected.Value, true, v, Clip(found), en, fa);

            answers.TryGetValue(expected.Name, out var answer);
            if (NotAnswered(answer, out var error)) { yield return NotChecked(Make, error); continue; }
            var key = PublicKey(expected.Value);
            var published = answer!.Values.FirstOrDefault(v => PublicKey(v) is not null);
            if (published is null)
            {
                yield return Make(MailDnsVerdict.Missing, null,
                    $"There is no DKIM key at {expected.Name}. Add the TXT record shown; without it, mail from this domain goes to spam.",
                    $"کلید DKIM در {expected.Name} نیست. رکورد TXT نشان‌داده‌شده را اضافه کن؛ بدون آن ایمیل‌های این دامنه به اسپم می‌رود.");
                continue;
            }
            yield return key is not null && answer.Values.Any(v => PublicKey(v) == key)
                ? Make(MailDnsVerdict.Ok, published,
                    "The DKIM key is published.",
                    "کلید DKIM منتشر شده است.")
                : Make(MailDnsVerdict.Wrong, published,
                    $"{expected.Name} holds a different DKIM key from the one this server signs with. Replace its value with the one shown.",
                    $"کلید DKIM در {expected.Name} با کلیدی که این سرور با آن امضا می‌کند فرق دارد. مقدارش را با مقدار نشان‌داده‌شده عوض کن.");
        }
    }

    private static MailDnsRecordCheck Dmarc(MailDnsExpectation e, DnsAnswer<string>? answer)
    {
        MailDnsRecordCheck Make(MailDnsVerdict v, string? found, string en, string fa) =>
            new(MailDnsChecks.Dmarc, "TXT", e.DmarcName, e.DmarcValue, false, v, Clip(found), en, fa);

        if (NotAnswered(answer, out var error)) return NotChecked(Make, error);
        var policy = answer!.Values.FirstOrDefault(v => v.Trim().StartsWith("v=DMARC1", StringComparison.OrdinalIgnoreCase));
        return policy is not null
            ? Make(MailDnsVerdict.Ok, policy,
                "A DMARC policy is published.",
                "سیاست DMARC منتشر شده است.")
            : Make(MailDnsVerdict.Missing, null,
                $"No DMARC policy is published. Recommended: a TXT record at {e.DmarcName}: {e.DmarcValue}",
                $"سیاست DMARC منتشر نشده. پیشنهاد می‌شود یک رکورد TXT در {e.DmarcName} با مقدار {e.DmarcValue} اضافه کنی.");
    }

    /// <summary>The <c>p=</c> tag of a DKIM record with whitespace removed, or null if it has none.</summary>
    internal static string? PublicKey(string record)
    {
        foreach (var tag in record.Split(';'))
        {
            var parts = tag.Split('=', 2);
            if (parts.Length == 2 && parts[0].Trim().Equals("p", StringComparison.OrdinalIgnoreCase))
            {
                var key = string.Concat(parts[1].Where(c => !char.IsWhiteSpace(c)));
                return key.Length == 0 ? null : key;
            }
        }
        return null;
    }

    private static bool NotAnswered<T>(DnsAnswer<T>? answer, out string error)
    {
        error = answer?.Error ?? "no answer";
        return answer is null || answer.Outcome == DnsLookupOutcome.Failed;
    }

    private static MailDnsRecordCheck NotChecked(
        Func<MailDnsVerdict, string?, string, string, MailDnsRecordCheck> make, string error) =>
        make(MailDnsVerdict.NotChecked, null,
            $"The DNS lookup did not answer ({Clip(error)}); it will be tried again.",
            $"پرس‌وجوی DNS جواب نداد ({Clip(error)})؛ دوباره امتحان می‌شود.");

    private static string? Clip(string? value) =>
        value is null ? null : value.Length <= FoundLimit ? value : value[..FoundLimit] + "…";
}
