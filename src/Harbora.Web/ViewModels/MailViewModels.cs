using Harbora.Domain.Mail;
using Harbora.Domain.Servers;

namespace Harbora.Web.ViewModels;

public sealed class MailPageViewModel
{
    public MailServer? Server { get; init; }
    public string? MailOriginHost { get; init; }
    public IReadOnlyList<MailDomain> Domains { get; init; } = [];
    public IReadOnlyList<Server> AvailableServers { get; init; } = [];
    public bool CanManagePlatform { get; init; }
    public string Currency { get; init; } = "IRR";

    /// <summary>The last "Check server" result, in the reader's language; null when none was run.</summary>
    public IReadOnlyList<MailServerCheckLine>? ServerChecks { get; init; }

    /// <summary>True when the mail server runs on the panel's own host, behind its Traefik.</summary>
    public bool ServerIsLocal { get; init; }
}

/// <summary>One "Check server" line, carried through TempData. <c>Ok</c> null: not tested.</summary>
public sealed record MailServerCheckLine(string Name, bool? Ok, string Detail);
