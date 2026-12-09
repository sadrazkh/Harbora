using System.Net.Sockets;
using Harbora.Application.Abstractions;
using Harbora.Domain.Mail;

namespace Harbora.Infrastructure.Mail;

/// <summary>Opens a TCP connection and says whether it was accepted. A seam for the tests.</summary>
public interface IMailPortProbe
{
    Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct);
}

public sealed class TcpMailPortProbe : IMailPortProbe
{
    public async Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>One line of the server check. <c>Ok</c> is null when the question could not be asked.</summary>
public sealed record MailServerCheck(string Name, bool? Ok, string Detail, string DetailFa);

/// <summary>
/// What an operator needs to know after installing the mail server: does its name resolve, does
/// its address resolve back to that name (receivers distrust a sender whose reverse DNS does not
/// match), do the mail ports answer, and can this host send on port 25 at all (many providers block
/// it until asked). On demand only; nothing here runs on a timer.
///
/// <para>
/// The probes run from the panel. For a mail server on the panel's own host, the port lines say
/// that the ports answer, not that a firewall in front of the host lets the world in; and for a
/// remote server, outbound 25 is tested from the panel's host, not the mail server's. Each line says
/// which of those it is.
/// </para>
/// </summary>
public sealed class MailServerChecks(IMailDnsLookup dns, IMailPortProbe ports)
{
    public static readonly int[] InboundPorts = [25, 465, 587, 993, 443];

    /// <summary>A public mail exchanger that answers on 25 to anyone; used only to test outbound 25.</summary>
    public const string OutboundProbeHost = "gmail-smtp-in.l.google.com";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<IReadOnlyList<MailServerCheck>> RunAsync(MailServer server, bool isLocal, CancellationToken ct)
    {
        var host = server.PublicHostname;
        var lines = new List<MailServerCheck>();

        var addresses = await dns.AddressesAsync(host, ct);
        lines.Add(addresses.Outcome switch
        {
            DnsLookupOutcome.Answered => new("A/AAAA", true,
                $"{host} resolves to {string.Join(", ", addresses.Values)}.",
                $"{host} به {string.Join("، ", addresses.Values)} اشاره می‌کند."),
            DnsLookupOutcome.NoRecords => new("A/AAAA", false,
                $"{host} has no address. Add an A record pointing at the mail server's IP.",
                $"{host} هیچ آدرسی ندارد. یک رکورد A به IP سرور ایمیل اضافه کن."),
            _ => new("A/AAAA", null,
                $"The address of {host} could not be looked up: {addresses.Error}",
                $"آدرس {host} پیدا نشد (پاسخی نیامد): {addresses.Error}")
        });

        foreach (var address in addresses.Values.Take(2))
        {
            var reverse = await dns.ReverseAsync(address, ct);
            var matches = reverse.Values.Any(n => string.Equals(n.TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase));
            lines.Add(reverse.Outcome switch
            {
                DnsLookupOutcome.Answered when matches => new($"PTR {address}", true,
                    $"{address} resolves back to {host}.",
                    $"{address} برعکس هم به {host} برمی‌گردد."),
                DnsLookupOutcome.Answered => new($"PTR {address}", false,
                    $"{address} resolves back to {string.Join(", ", reverse.Values)}, not {host}. Set the reverse DNS at your server provider.",
                    $"{address} برعکس به {string.Join("، ", reverse.Values)} برمی‌گردد، نه {host}. reverse DNS را در پنل ارائه‌دهنده‌ی سرور تنظیم کن."),
                DnsLookupOutcome.NoRecords => new($"PTR {address}", false,
                    $"{address} has no reverse DNS. Set it to {host} at your server provider; many receivers reject mail without it.",
                    $"{address} هیچ reverse DNS ندارد. آن را در پنل ارائه‌دهنده‌ی سرور روی {host} بگذار؛ خیلی از گیرنده‌ها بدون آن ایمیل را رد می‌کنند."),
                _ => new($"PTR {address}", null,
                    $"The reverse DNS of {address} could not be looked up: {reverse.Error}",
                    $"reverse DNS آدرس {address} پیدا نشد (پاسخی نیامد): {reverse.Error}")
            });
        }

        var vantage = isLocal
            ? (" Tested from this host, so a firewall in front of it is not seen.", " از همین میزبان آزموده شد، پس فایروالی که جلوی آن است دیده نمی‌شود.")
            : ("", "");
        foreach (var port in InboundPorts)
        {
            if (addresses.Outcome != DnsLookupOutcome.Answered)
            {
                lines.Add(new($"TCP {port}", null,
                    $"Port {port} was not tested: {host} has no address.",
                    $"پورت {port} آزموده نشد: {host} آدرسی ندارد."));
                continue;
            }
            var open = await ports.CanConnectAsync(host, port, Timeout, ct);
            lines.Add(open
                ? new($"TCP {port}", true, $"{host}:{port} answers.{vantage.Item1}", $"{host}:{port} پاسخ می‌دهد.{vantage.Item2}")
                : new($"TCP {port}", false,
                    $"{host}:{port} does not answer. Check the server's firewall and that the mail container is running.",
                    $"{host}:{port} پاسخ نمی‌دهد. فایروال سرور و روشن بودن کانتینر ایمیل را بررسی کن."));
        }

        var outbound = await ports.CanConnectAsync(OutboundProbeHost, 25, Timeout, ct);
        var where = isLocal
            ? ("this host", "این میزبان")
            : ("the panel's host (not the mail server's)", "میزبان پنل (نه سرور ایمیل)");
        lines.Add(outbound
            ? new("Outbound 25", true,
                $"{where.Item1} can open port 25 to other mail servers.",
                $"{where.Item2} می‌تواند به پورت ۲۵ سرورهای ایمیل دیگر وصل شود.")
            : new("Outbound 25", false,
                $"{where.Item1} cannot open port 25 to other mail servers; mail cannot be delivered. Ask the provider to unblock it, or send through a relay.",
                $"{where.Item2} نمی‌تواند به پورت ۲۵ سرورهای ایمیل دیگر وصل شود و ایمیل ارسال نمی‌شود. از ارائه‌دهنده بخواه آن را باز کند، یا از یک relay استفاده کن."));
        return lines;
    }
}
