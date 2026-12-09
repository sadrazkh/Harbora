using System.Net;
using DnsClient;
using DnsClient.Protocol;
using Harbora.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace Harbora.Infrastructure.Mail;

/// <summary>
/// DNS lookups for mail-domain verification, asked of the zone's own authoritative servers.
///
/// <para>
/// The customer adds a record and presses "Check now" a minute later. A recursive resolver that was
/// asked a moment earlier still holds the negative answer for as long as the zone's SOA minimum
/// says (often an hour), so the panel would insist the record is missing while every DNS tool the
/// customer tries shows it. Asking the authoritative servers, with caching off, sees the record as
/// soon as the zone serves it. When that path cannot answer — no NS found, the servers refuse, or
/// the name is a CNAME into another zone — the question goes to the system resolver instead, so the
/// worst case is the ordinary, cached answer.
/// </para>
///
/// <para>
/// Registered scoped: the zone → servers map is reused across the handful of questions one check
/// asks, and dropped with the request or the verifier's pass.
/// </para>
/// </summary>
public sealed class MailDnsLookup(ILogger<MailDnsLookup> log) : IMailDnsLookup
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    private readonly LookupClient _recursive = new(new LookupClientOptions
    {
        UseCache = false,
        Timeout = Timeout,
        Retries = 1,
        ThrowDnsErrors = false,
        UseTcpFallback = true
    });

    private readonly Dictionary<string, IReadOnlyList<IPAddress>> _zoneServers = new(StringComparer.OrdinalIgnoreCase);

    public async Task<DnsAnswer<string>> TxtAsync(string name, CancellationToken ct)
    {
        var (response, error) = await QueryAsync(name, QueryType.TXT, ct);
        if (response is null) return DnsAnswer<string>.Failure(error!);
        return DnsAnswer<string>.Of(response.Answers.TxtRecords()
            .Select(r => string.Concat(r.Text))
            .ToList());
    }

    public async Task<DnsAnswer<DnsMxRecord>> MxAsync(string name, CancellationToken ct)
    {
        var (response, error) = await QueryAsync(name, QueryType.MX, ct);
        if (response is null) return DnsAnswer<DnsMxRecord>.Failure(error!);
        return DnsAnswer<DnsMxRecord>.Of(response.Answers.MxRecords()
            .Select(r => new DnsMxRecord(r.Preference, StalwartZoneParser.Normalize(r.Exchange.Value)))
            .ToList());
    }

    public async Task<DnsAnswer<string>> AddressesAsync(string host, CancellationToken ct)
    {
        var addresses = new List<string>();
        foreach (var type in new[] { QueryType.A, QueryType.AAAA })
        {
            var (response, error) = await QueryAsync(host, type, ct);
            if (response is null) return DnsAnswer<string>.Failure(error!);
            addresses.AddRange(response.Answers.ARecords().Select(r => r.Address.ToString()));
            addresses.AddRange(response.Answers.AaaaRecords().Select(r => r.Address.ToString()));
        }
        return DnsAnswer<string>.Of(addresses.Distinct().ToList());
    }

    public async Task<DnsAnswer<string>> ReverseAsync(string address, CancellationToken ct)
    {
        if (!IPAddress.TryParse(address, out var ip)) return DnsAnswer<string>.Failure($"{address} is not an IP address.");
        try
        {
            var response = await _recursive.QueryReverseAsync(ip, ct);
            if (IsFailure(response)) return DnsAnswer<string>.Failure(Describe(response));
            return DnsAnswer<string>.Of(response.Answers.PtrRecords()
                .Select(r => StalwartZoneParser.Normalize(r.PtrDomainName.Value))
                .ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DnsAnswer<string>.Failure(ex.Message);
        }
    }

    private async Task<(IDnsQueryResponse? Response, string? Error)> QueryAsync(
        string name, QueryType type, CancellationToken ct)
    {
        try
        {
            var servers = await AuthoritativeServersAsync(name, ct);
            if (servers.Count > 0)
            {
                var direct = new LookupClient(new LookupClientOptions(servers.ToArray())
                {
                    UseCache = false,
                    Recursion = false,
                    Timeout = Timeout,
                    Retries = 1,
                    ThrowDnsErrors = false,
                    UseTcpFallback = true
                });
                try
                {
                    var answer = await direct.QueryAsync(name, type, QueryClass.IN, ct);
                    // A CNAME with nothing of the asked type points into another zone this server
                    // does not hold; the recursive resolver follows it.
                    var onlyCname = answer.Answers.Count > 0 && answer.Answers.All(r => r is CNameRecord);
                    if (!IsFailure(answer) && !onlyCname) return (answer, null);
                }
                catch (DnsResponseException e)
                {
                    log.LogDebug(e, "Authoritative lookup of {Name} {Type} failed; asking the system resolver.", name, type);
                }
            }

            var recursive = await _recursive.QueryAsync(name, type, QueryClass.IN, ct);
            return IsFailure(recursive) ? (null, Describe(recursive)) : (recursive, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>
    /// The addresses of the servers authoritative for the zone holding <paramref name="name"/>.
    /// The zone apex comes from the NS answer for the name itself, or from the SOA the resolver
    /// returns in the authority section when the name is below the apex.
    /// </summary>
    private async Task<IReadOnlyList<IPAddress>> AuthoritativeServersAsync(string name, CancellationToken ct)
    {
        try
        {
            var probe = await _recursive.QueryAsync(name, QueryType.NS, QueryClass.IN, ct);
            var zone = probe.Answers.NsRecords().Any()
                ? StalwartZoneParser.Normalize(name)
                : probe.Authorities.SoaRecords().Select(s => StalwartZoneParser.Normalize(s.DomainName.Value)).FirstOrDefault();
            if (string.IsNullOrEmpty(zone)) return [];
            if (_zoneServers.TryGetValue(zone, out var known)) return known;

            var nsResponse = zone == StalwartZoneParser.Normalize(name)
                ? probe
                : await _recursive.QueryAsync(zone, QueryType.NS, QueryClass.IN, ct);
            var addresses = new List<IPAddress>();
            foreach (var ns in nsResponse.Answers.NsRecords().Take(3))
            {
                var a = await _recursive.QueryAsync(ns.NSDName.Value, QueryType.A, QueryClass.IN, ct);
                addresses.AddRange(a.Answers.ARecords().Select(r => r.Address));
            }
            var servers = addresses.Distinct().Take(3).ToList();
            _zoneServers[zone] = servers;
            return servers;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogDebug(ex, "Could not find the authoritative servers for {Name}.", name);
            return [];
        }
    }

    /// <summary>NXDOMAIN is an answer ("it does not exist"), not a failure.</summary>
    private static bool IsFailure(IDnsQueryResponse response) =>
        response.HasError && response.Header.ResponseCode != DnsHeaderResponseCode.NotExistentDomain;

    private static string Describe(IDnsQueryResponse response) =>
        string.IsNullOrWhiteSpace(response.ErrorMessage) ? response.Header.ResponseCode.ToString() : response.ErrorMessage;
}
