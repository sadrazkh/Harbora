using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Harbora.Data.Migrations
{
    /// <inheritdoc />
    public partial class MailDomainVerification : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MailDomains_Domain",
                table: "MailDomains");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DnsCheckedAt",
                table: "MailDomains",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DnsDetail",
                table: "MailDomains",
                type: "character varying(4096)",
                maxLength: 4096,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DnsPassed",
                table: "MailDomains",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextDnsCheckAt",
                table: "MailDomains",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VerificationToken",
                table: "MailDomains",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "VerifiedAt",
                table: "MailDomains",
                type: "timestamp with time zone",
                nullable: true);

            // Domains created before ownership proof existed were Ready the moment they were typed.
            // They keep working: they count as verified when they were created, and the DNS checker
            // (NextDnsCheckAt null = due) looks at their records on its first pass.
            migrationBuilder.Sql(
                "UPDATE \"MailDomains\" SET \"VerifiedAt\" = \"CreatedAt\" WHERE \"Mode\" = 0 AND \"Status\" = 1;");

            migrationBuilder.CreateIndex(
                name: "IX_MailDomains_Domain",
                table: "MailDomains",
                column: "Domain",
                unique: true,
                filter: "\"Status\" <> 4");

            migrationBuilder.CreateIndex(
                name: "IX_MailDomains_NextDnsCheckAt",
                table: "MailDomains",
                column: "NextDnsCheckAt");

            migrationBuilder.CreateIndex(
                name: "IX_MailDomains_WorkspaceId_Domain",
                table: "MailDomains",
                columns: new[] { "WorkspaceId", "Domain" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MailDomains_Domain",
                table: "MailDomains");

            migrationBuilder.DropIndex(
                name: "IX_MailDomains_NextDnsCheckAt",
                table: "MailDomains");

            migrationBuilder.DropIndex(
                name: "IX_MailDomains_WorkspaceId_Domain",
                table: "MailDomains");

            migrationBuilder.DropColumn(
                name: "DnsCheckedAt",
                table: "MailDomains");

            migrationBuilder.DropColumn(
                name: "DnsDetail",
                table: "MailDomains");

            migrationBuilder.DropColumn(
                name: "DnsPassed",
                table: "MailDomains");

            migrationBuilder.DropColumn(
                name: "NextDnsCheckAt",
                table: "MailDomains");

            migrationBuilder.DropColumn(
                name: "VerificationToken",
                table: "MailDomains");

            migrationBuilder.DropColumn(
                name: "VerifiedAt",
                table: "MailDomains");

            migrationBuilder.CreateIndex(
                name: "IX_MailDomains_Domain",
                table: "MailDomains",
                column: "Domain",
                unique: true);
        }
    }
}
