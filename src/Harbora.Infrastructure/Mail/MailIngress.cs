using System.Text;
using Harbora.Application.Abstractions;
using Harbora.Data;
using Harbora.Domain.Mail;
using Harbora.Infrastructure.Deployments;
using Harbora.Infrastructure.Proxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Harbora.Infrastructure.Mail;

/// <summary>
/// Lets Stalwart run on the panel's own host, where Harbora's Traefik already owns port 443.
///
/// <para>
/// SMTP and IMAP (25, 465, 587, 993) are published straight from the mail container, because SPF,
/// rate limits and Stalwart's auto-ban all need the sender's real address. HTTPS (JMAP, autoconfig,
/// the web admin, and TLS-ALPN-01 for Stalwart's own certificate) arrives on Traefik's 443 and is
/// handed to the container untouched: a TCP router matching the mail host's SNI with TLS passthrough,
/// the setup Stalwart's documentation gives for Traefik. Stalwart keeps terminating TLS itself.
/// </para>
///
/// <para>
/// The route is its own file beside the panel's (<c>/dynamic/mail.yml</c>), written atomically the
/// way <see cref="Networking.CloudflarePlatformService"/> writes <c>cloudflare.yml</c>, so the proxy
/// engine that rewrites <c>harbora.yml</c> never has to know about it. With no active local mail
/// server the file is deleted rather than left empty: Traefik rejects an empty section, and a
/// rejected file in a watched directory takes the whole directory's configuration with it.
/// </para>
///
/// <para>
/// The proxy and the panel are joined to the mail network so that Traefik can reach
/// <c>harbora-mail:443</c> and the panel can manage Stalwart at <c>http://harbora-mail:8080</c>
/// without 8080 being public. A remote mail server has no Traefik in front of it and keeps its own
/// published ports; nothing here applies to it.
/// </para>
/// </summary>
public sealed class MailIngress(
    IServerEngineFactory engines,
    IOptions<HarboraRuntimeOptions> runtime,
    IOptions<TraefikOptions> traefik,
    IConfiguration config,
    ILogger<MailIngress> log)
{
    public const string Network = "harbora-mail";

    /// <summary>The management URL a local mail server is reached at from the panel.</summary>
    public const string LocalManagementUrl = "http://harbora-mail:8080";

    public string ConfigPath => config["Mail:DynamicConfigPath"] is { Length: > 0 } path
        ? path
        : Path.Combine(Path.GetDirectoryName(traefik.Value.DynamicConfigPath) ?? "/dynamic", "mail.yml");

    /// <summary>
    /// Makes the route match the database: written for an active mail server on the local host that
    /// is being set up or is ready, removed otherwise. Returns a sentence when something could not be
    /// done; the caller decides whether that fails its own operation.
    /// </summary>
    public async Task<string?> SyncAsync(HarboraDbContext db, CancellationToken ct)
    {
        var local = await (
                from m in db.MailServers.IgnoreQueryFilters().AsNoTracking()
                join s in db.Servers.IgnoreQueryFilters().AsNoTracking() on m.ServerId equals s.Id
                where m.IsActive && s.IsLocal
                      && (m.Status == MailServerStatus.Provisioning || m.Status == MailServerStatus.Ready)
                select m)
            .FirstOrDefaultAsync(ct);

        if (local is null)
        {
            Remove();
            return null;
        }

        var problems = new List<string>();
        var docker = engines.Local;
        try
        {
            await docker.EnsureNetworkAsync(Network, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            problems.Add($"The {Network} network could not be created: {ex.Message}");
        }
        foreach (var container in new[] { runtime.Value.ProxyContainerName, runtime.Value.PanelContainerName })
        {
            try
            {
                await docker.ConnectNetworkAsync(container, Network, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                problems.Add($"{container} could not join the {Network} network: {ex.Message}");
            }
        }
        try
        {
            WriteAtomic(ConfigPath, Render(local.PublicHostname, local.ContainerName));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            problems.Add($"The HTTPS route for {local.PublicHostname} could not be written to {ConfigPath}: {ex.Message}");
        }

        if (problems.Count == 0) return null;
        var sentence = string.Join(" ", problems);
        log.LogWarning("Mail ingress for {Host} is incomplete: {Problems}", local.PublicHostname, sentence);
        return sentence;
    }

    /// <summary>The Traefik file for one mail host. Pure, for the tests.</summary>
    public static string Render(string publicHostname, string containerName)
    {
        var host = publicHostname.Trim().TrimEnd('.').ToLowerInvariant();
        return new StringBuilder()
            .AppendLine("# Written by Harbora (MailIngress). The platform mail server's HTTPS, passed through")
            .AppendLine("# to Stalwart untouched; SMTP and IMAP are published by the container itself.")
            .AppendLine("tcp:")
            .AppendLine("  routers:")
            .AppendLine("    harbora-mail-https:")
            .AppendLine($"      rule: \"HostSNI(`{host}`)\"")
            .AppendLine("      entryPoints:")
            .AppendLine("        - websecure")
            .AppendLine("      service: harbora-mail-https")
            .AppendLine("      tls:")
            .AppendLine("        passthrough: true")
            .AppendLine("  services:")
            .AppendLine("    harbora-mail-https:")
            .AppendLine("      loadBalancer:")
            .AppendLine("        servers:")
            .AppendLine($"          - address: \"{containerName}:443\"")
            .ToString();
    }

    private void Remove()
    {
        try
        {
            if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "The mail route {Path} could not be removed.", ConfigPath);
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"No directory for {path}.");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
