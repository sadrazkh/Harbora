using Harbora.Domain.Common;

namespace Harbora.Domain.Mail;

public enum MailResourceStatus
{
    Provisioning = 0,
    Ready = 1,
    Failed = 2,
    Disabled = 3,

    /// <summary>
    /// A managed domain the workspace has claimed but not yet proven it owns: it waits for the
    /// ownership TXT record. Nothing exists in Stalwart for it, it is never billed, and it blocks
    /// nobody else — several workspaces may hold a pending claim on one name, and the first to
    /// prove ownership gets it (the unique index on <c>Domain</c> skips this status).
    /// </summary>
    PendingVerification = 4
}

/// <summary>
/// Which of a managed domain's DNS records were found correct at the last check. Stored as an
/// integer; append new flags, never renumber.
/// </summary>
[Flags]
public enum MailDnsChecks
{
    None = 0,
    Ownership = 1,
    Mx = 2,
    Spf = 4,
    Dkim = 8,
    Dmarc = 16,

    /// <summary>The three records mail cannot be delivered and trusted without.</summary>
    MailFlow = Mx | Spf | Dkim
}

public enum MailDomainMode
{
    Managed = 0,
    External = 1
}

public sealed class MailDomain : BaseEntity
{
    public Guid WorkspaceId { get; set; }
    public Guid? MailServerId { get; set; }
    public MailDomainMode Mode { get; set; } = MailDomainMode.Managed;
    public string Domain { get; set; } = string.Empty;
    public string? ProviderObjectId { get; set; }
    public string? ExternalProviderName { get; set; }
    public string? ExternalAdminUrl { get; set; }
    public string? ExternalImapHost { get; set; }
    public int? ExternalImapPort { get; set; }
    public string? ExternalSmtpHost { get; set; }
    public int? ExternalSmtpPort { get; set; }
    public string? DnsZone { get; set; }
    public MailResourceStatus Status { get; set; } = MailResourceStatus.Provisioning;
    public string? LastError { get; set; }
    public long RatePerHourMinor { get; set; }

    /// <summary>The value the workspace publishes at <c>_harbora-verify.&lt;domain&gt;</c> to prove ownership.</summary>
    public string? VerificationToken { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public DateTimeOffset? DnsCheckedAt { get; set; }
    public DateTimeOffset? NextDnsCheckAt { get; set; }
    public MailDnsChecks DnsPassed { get; set; }

    /// <summary>The last check's per-record verdicts, one line each, English and Persian.</summary>
    public string? DnsDetail { get; set; }

    public MailServer? MailServer { get; set; }
    public ICollection<MailMailbox> Mailboxes { get; set; } = [];
}

public sealed class MailMailbox : BaseEntity
{
    public Guid WorkspaceId { get; set; }
    public Guid MailDomainId { get; set; }
    public string LocalPart { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? ProviderObjectId { get; set; }
    public MailResourceStatus Status { get; set; } = MailResourceStatus.Provisioning;
    public string? LastError { get; set; }
    public long QuotaBytes { get; set; }
    public long RatePerHourMinor { get; set; }
    public MailDomain? MailDomain { get; set; }
}
