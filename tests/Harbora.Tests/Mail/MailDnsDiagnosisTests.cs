using FluentAssertions;
using Harbora.Application.Abstractions;
using Harbora.Domain.Mail;
using Harbora.Infrastructure.Mail;
using Xunit;

namespace Harbora.Tests.Mail;

public sealed class MailDnsDiagnosisTests
{
    private const string Domain = "example.org";
    private const string Host = "mail.platform.net";
    private const string Key = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA";
    private const string DkimName = "v1-rsa-20261209._domainkey.example.org";

    private static readonly IReadOnlyList<ZoneRecord> Zone =
    [
        new(Domain, "MX", "10 mail.platform.net."),
        new(Domain, "TXT", "v=spf1 mx -all"),
        new(DkimName, "TXT", $"v=DKIM1; k=rsa; h=sha256; p={Key}"),
        new("_dmarc.example.org", "TXT", "v=DMARC1; p=reject; rua=mailto:postmaster@example.org")
    ];

    private static MailDnsExpectation Pending(string token = "tok123") =>
        new(Domain, token, Host, [], CheckOwnership: true, CheckMail: false);

    private static MailDnsExpectation Active(IReadOnlyList<ZoneRecord>? zone = null) =>
        new(Domain, "tok123", Host, zone ?? Zone, CheckOwnership: false, CheckMail: true);

    private static DnsAnswer<string> Txt(params string[] values) => DnsAnswer<string>.Of(values);

    private static MailDnsProbe MailProbe(
        DnsAnswer<DnsMxRecord>? mx = null, DnsAnswer<string>? apex = null, DnsAnswer<string>? dmarc = null,
        DnsAnswer<string>? dkim = null, DnsAnswer<string>? addresses = null) =>
        new(null,
            mx ?? DnsAnswer<DnsMxRecord>.Of([new DnsMxRecord(10, Host)]),
            apex ?? Txt("v=spf1 mx -all"),
            dmarc ?? Txt("v=DMARC1; p=reject"),
            new Dictionary<string, DnsAnswer<string>> { [DkimName] = dkim ?? Txt($"v=DKIM1; k=rsa; p={Key}") },
            addresses ?? Txt("203.0.113.10"));

    private static MailDnsRecordCheck Row(MailDnsReport report, MailDnsChecks check) =>
        report.Records.Single(r => r.Check == check);

    [Fact]
    public void A_pending_domain_is_asked_only_for_its_ownership_token()
    {
        var report = MailDnsDiagnosis.Diagnose(Pending(),
            new MailDnsProbe(Txt("harbora-verify=tok123"), null, null, null, new Dictionary<string, DnsAnswer<string>>(), null));

        report.Records.Should().ContainSingle();
        var row = report.Records[0];
        row.Type.Should().Be("TXT");
        row.Name.Should().Be("_harbora-verify.example.org");
        row.Expected.Should().Be("harbora-verify=tok123");
        row.Verdict.Should().Be(MailDnsVerdict.Ok);
        report.OwnershipProven.Should().BeTrue();
    }

    [Fact]
    public void Another_workspaces_token_at_the_same_name_does_not_prove_ownership()
    {
        var report = MailDnsDiagnosis.Diagnose(Pending(),
            new MailDnsProbe(Txt("harbora-verify=someone-else"), null, null, null, new Dictionary<string, DnsAnswer<string>>(), null));

        report.OwnershipProven.Should().BeFalse();
        var row = report.Records[0];
        row.Verdict.Should().Be(MailDnsVerdict.Wrong);
        row.Found.Should().Be("harbora-verify=someone-else");
        row.MessageFa.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void A_missing_token_says_to_add_it_in_both_languages()
    {
        var report = MailDnsDiagnosis.Diagnose(Pending(),
            new MailDnsProbe(DnsAnswer<string>.None, null, null, null, new Dictionary<string, DnsAnswer<string>>(), null));

        var row = report.Records[0];
        row.Verdict.Should().Be(MailDnsVerdict.Missing);
        row.Message.Should().Contain("_harbora-verify.example.org");
        row.MessageFa.Should().Contain("_harbora-verify.example.org").And.Contain("اضافه کن");
    }

    [Fact]
    public void A_lookup_that_did_not_answer_is_not_checked_rather_than_missing()
    {
        var report = MailDnsDiagnosis.Diagnose(Pending(),
            new MailDnsProbe(DnsAnswer<string>.Failure("timeout"), null, null, null, new Dictionary<string, DnsAnswer<string>>(), null));

        report.Records[0].Verdict.Should().Be(MailDnsVerdict.NotChecked);
        report.OwnershipProven.Should().BeFalse();
        report.AnyNotChecked.Should().BeTrue();
    }

    [Fact]
    public void A_fully_published_domain_passes_every_check_and_mail_flows()
    {
        var report = MailDnsDiagnosis.Diagnose(Active(), MailProbe());

        report.Records.Should().OnlyContain(r => r.Verdict == MailDnsVerdict.Ok);
        report.Passed.Should().Be(MailDnsChecks.Mx | MailDnsChecks.Spf | MailDnsChecks.Dkim | MailDnsChecks.Dmarc);
        report.MailFlows.Should().BeTrue();
    }

    [Fact]
    public void Mx_must_have_this_server_among_the_lowest_preference_hosts()
    {
        var report = MailDnsDiagnosis.Diagnose(Active(), MailProbe(mx: DnsAnswer<DnsMxRecord>.Of(
            [new DnsMxRecord(1, "aspmx.l.google.com"), new DnsMxRecord(10, Host)])));

        var row = Row(report, MailDnsChecks.Mx);
        row.Verdict.Should().Be(MailDnsVerdict.Wrong);
        row.Found.Should().Contain("1 aspmx.l.google.com");
        report.MailFlows.Should().BeFalse();
    }

    [Fact]
    public void No_mx_at_all_is_missing_and_names_the_record_to_add()
    {
        var row = Row(MailDnsDiagnosis.Diagnose(Active(), MailProbe(mx: DnsAnswer<DnsMxRecord>.None)), MailDnsChecks.Mx);

        row.Verdict.Should().Be(MailDnsVerdict.Missing);
        row.Expected.Should().Be("10 mail.platform.net");
    }

    [Theory]
    [InlineData("v=spf1 mx -all", MailDnsVerdict.Ok)]
    [InlineData("v=spf1 +mx ~all", MailDnsVerdict.Ok)]
    [InlineData("v=spf1 a:mail.platform.net -all", MailDnsVerdict.Ok)]
    [InlineData("v=spf1 ip4:203.0.113.10 -all", MailDnsVerdict.Ok)]
    [InlineData("v=spf1 ip4:203.0.113.0/24 -all", MailDnsVerdict.Ok)]
    [InlineData("v=spf1 include:_spf.google.com ~all", MailDnsVerdict.Wrong)]
    [InlineData("v=spf1 -mx -all", MailDnsVerdict.Wrong)]
    [InlineData("v=spf1 mx +all", MailDnsVerdict.Wrong)]
    [InlineData("v=spf1 ip4:198.51.100.7 -all", MailDnsVerdict.Wrong)]
    public void Spf_counts_only_terms_that_let_this_server_send(string record, MailDnsVerdict expected) =>
        Row(MailDnsDiagnosis.Diagnose(Active(), MailProbe(apex: Txt(record, "google-site-verification=abc"))), MailDnsChecks.Spf)
            .Verdict.Should().Be(expected);

    [Fact]
    public void Two_spf_records_are_an_error_even_when_each_is_correct()
    {
        var row = Row(MailDnsDiagnosis.Diagnose(Active(), MailProbe(apex: Txt("v=spf1 mx -all", "v=spf1 include:x -all"))), MailDnsChecks.Spf);

        row.Verdict.Should().Be(MailDnsVerdict.Wrong);
        row.Message.Should().Contain("2 SPF records");
    }

    [Fact]
    public void A_dkim_record_with_a_different_key_is_wrong_and_a_missing_one_is_missing()
    {
        Row(MailDnsDiagnosis.Diagnose(Active(), MailProbe(dkim: Txt("v=DKIM1; k=rsa; p=OTHERKEY"))), MailDnsChecks.Dkim)
            .Verdict.Should().Be(MailDnsVerdict.Wrong);
        Row(MailDnsDiagnosis.Diagnose(Active(), MailProbe(dkim: DnsAnswer<string>.None)), MailDnsChecks.Dkim)
            .Verdict.Should().Be(MailDnsVerdict.Missing);
    }

    [Fact]
    public void A_dkim_key_published_with_whitespace_inside_still_matches()
    {
        var spaced = "v=DKIM1; k=rsa; p=" + Key[..10] + " " + Key[10..];
        Row(MailDnsDiagnosis.Diagnose(Active(), MailProbe(dkim: Txt(spaced))), MailDnsChecks.Dkim)
            .Verdict.Should().Be(MailDnsVerdict.Ok);
    }

    [Fact]
    public void Without_the_zone_from_stalwart_dkim_is_not_checked_and_the_customer_is_told_to_refresh()
    {
        var zoneWithoutDkim = Zone.Where(r => !r.Name.Contains("_domainkey")).ToList();
        var row = Row(MailDnsDiagnosis.Diagnose(Active(zoneWithoutDkim), MailProbe()), MailDnsChecks.Dkim);

        row.Verdict.Should().Be(MailDnsVerdict.NotChecked);
        row.Message.Should().Contain("Refresh DNS");
    }

    [Fact]
    public void A_missing_dmarc_policy_is_reported_but_does_not_stop_mail_from_flowing()
    {
        var report = MailDnsDiagnosis.Diagnose(Active(), MailProbe(dmarc: DnsAnswer<string>.None));

        var row = Row(report, MailDnsChecks.Dmarc);
        row.Verdict.Should().Be(MailDnsVerdict.Missing);
        row.Required.Should().BeFalse();
        report.MailFlows.Should().BeTrue();
    }

    [Fact]
    public void Expected_values_come_from_stalwarts_zone_with_defaults_when_it_has_none()
    {
        Active().SpfValue.Should().Be("v=spf1 mx -all");
        Active().DmarcValue.Should().StartWith("v=DMARC1; p=reject");
        Active([]).DmarcValue.Should().Be("v=DMARC1; p=quarantine; rua=mailto:postmaster@example.org");
        Active().DkimRecords.Should().ContainSingle(r => r.Name == DkimName);
    }

    [Fact]
    public void A_stored_report_round_trips_and_stays_inside_its_column_with_persian_intact()
    {
        var report = MailDnsDiagnosis.Diagnose(Active(), MailProbe(dmarc: DnsAnswer<string>.None));

        var json = StoredMailDnsCheck.Serialize(report);
        var back = StoredMailDnsCheck.Deserialize(json);

        json.Length.Should().BeLessThanOrEqualTo(StoredMailDnsCheck.ColumnLimit);
        json.Should().Contain("سیاست DMARC");
        back.Select(r => (r.Check, r.Verdict)).Should().Equal(report.Records.Select(r => (r.Check, r.Verdict)));
        StoredMailDnsCheck.Deserialize("not json").Should().BeEmpty();
    }
}
