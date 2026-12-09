using System.Text.Json;
using System.Text.Json.Serialization;
using Harbora.Application.Abstractions;
using Harbora.Domain.Mail;

namespace Harbora.Infrastructure.Mail;

/// <summary>
/// Asks DNS the questions a <see cref="MailDnsExpectation"/> needs and hands the answers to
/// <see cref="MailDnsDiagnosis"/>. Kept thin on purpose: the rules live in the pure diagnosis.
/// </summary>
public sealed class MailDnsInspector(IMailDnsLookup lookup)
{
    public async Task<MailDnsReport> InspectAsync(MailDnsExpectation e, CancellationToken ct)
    {
        DnsAnswer<string>? ownership = null, apex = null, dmarc = null, addresses = null;
        DnsAnswer<DnsMxRecord>? mx = null;
        var dkim = new Dictionary<string, DnsAnswer<string>>(StringComparer.Ordinal);

        if (e.CheckOwnership) ownership = await lookup.TxtAsync(e.OwnershipName, ct);
        if (e.CheckMail)
        {
            mx = await lookup.MxAsync(e.Domain, ct);
            apex = await lookup.TxtAsync(e.Domain, ct);
            dmarc = await lookup.TxtAsync(e.DmarcName, ct);
            addresses = await lookup.AddressesAsync(e.MailHost, ct);
            foreach (var record in e.DkimRecords)
                dkim[record.Name] = await lookup.TxtAsync(record.Name, ct);
        }
        return MailDnsDiagnosis.Diagnose(e, new MailDnsProbe(ownership, mx, apex, dmarc, dkim, addresses));
    }

    /// <summary>
    /// Builds what a managed domain should publish. A pending domain is asked only for its ownership
    /// token — the mail records come after, because changing MX before the mailboxes exist here
    /// would bounce mail that the old provider still receives.
    /// </summary>
    public static MailDnsExpectation ExpectationFor(MailDomain domain, string mailHost) =>
        new(domain.Domain,
            domain.VerificationToken,
            mailHost,
            StalwartZoneParser.Parse(domain.DnsZone, domain.Domain),
            CheckOwnership: domain.Status == MailResourceStatus.PendingVerification,
            CheckMail: domain.Status == MailResourceStatus.Ready);
}

/// <summary>
/// The stored form of a check, for the page to show without asking DNS on every load (the Domains
/// page follows the same rule). Expected values are not stored: they are rebuilt from the zone.
/// </summary>
public sealed record StoredMailDnsCheck(
    [property: JsonPropertyName("c")] MailDnsChecks Check,
    [property: JsonPropertyName("n")] string Name,
    [property: JsonPropertyName("v")] MailDnsVerdict Verdict,
    [property: JsonPropertyName("f")] string? Found,
    [property: JsonPropertyName("m")] string Message,
    [property: JsonPropertyName("mf")] string MessageFa)
{
    /// <summary>The <c>DnsDetail</c> column's length.</summary>
    public const int ColumnLimit = 4096;

    // Persian would otherwise be stored as \uXXXX escapes, six characters each, and overflow the
    // column. The text is only ever rendered through Razor, which encodes it for HTML.
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Serialize(MailDnsReport report)
    {
        var rows = report.Records.Select(r => new StoredMailDnsCheck(r.Check, r.Name, r.Verdict, r.Found, r.Message, r.MessageFa)).ToList();
        var json = JsonSerializer.Serialize(rows, Options);
        if (json.Length <= ColumnLimit) return json;
        // Found values are the long part (a DKIM key); the verdict and the sentence matter more.
        json = JsonSerializer.Serialize(rows.Select(r => r with { Found = null }), Options);
        if (json.Length <= ColumnLimit) return json;
        return JsonSerializer.Serialize(rows.Select(r => r with
        {
            Found = null,
            Message = Clip(r.Message, 120),
            MessageFa = Clip(r.MessageFa, 120)
        }), Options);
    }

    public static IReadOnlyList<StoredMailDnsCheck> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<StoredMailDnsCheck>>(json, Options) ?? []; }
        catch (JsonException) { return []; }
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}
