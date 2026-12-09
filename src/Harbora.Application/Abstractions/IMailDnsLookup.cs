namespace Harbora.Application.Abstractions;

/// <summary>What a DNS question came back with, kept apart from what the answer means.</summary>
public enum DnsLookupOutcome
{
    /// <summary>The name has records of the asked type; they are in <c>Values</c>.</summary>
    Answered = 0,
    /// <summary>A real answer: the name does not exist, or has no record of this type.</summary>
    NoRecords = 1,
    /// <summary>No answer could be had (timeout, SERVFAIL, refused). Never read as "missing".</summary>
    Failed = 2
}

public sealed record DnsAnswer<T>(DnsLookupOutcome Outcome, IReadOnlyList<T> Values, string? Error = null)
{
    public static DnsAnswer<T> None { get; } = new(DnsLookupOutcome.NoRecords, []);
    public static DnsAnswer<T> Failure(string error) => new(DnsLookupOutcome.Failed, [], error);
    public static DnsAnswer<T> Of(IReadOnlyList<T> values) =>
        values.Count == 0 ? None : new(DnsLookupOutcome.Answered, values);
}

/// <summary>One MX record; <c>Host</c> is lower case with no trailing dot.</summary>
public sealed record DnsMxRecord(int Preference, string Host);

/// <summary>
/// The DNS questions mail-domain verification asks: TXT (ownership token, SPF, DKIM, DMARC),
/// MX, the mail host's addresses and its reverse name. TXT values come back with their character
/// strings already joined, the way SPF and DKIM read them.
/// </summary>
public interface IMailDnsLookup
{
    Task<DnsAnswer<string>> TxtAsync(string name, CancellationToken ct);
    Task<DnsAnswer<DnsMxRecord>> MxAsync(string name, CancellationToken ct);
    Task<DnsAnswer<string>> AddressesAsync(string host, CancellationToken ct);
    Task<DnsAnswer<string>> ReverseAsync(string address, CancellationToken ct);
}
