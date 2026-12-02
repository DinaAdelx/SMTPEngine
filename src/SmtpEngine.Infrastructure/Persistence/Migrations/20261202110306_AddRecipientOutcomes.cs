using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmtpEngine.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRecipientOutcomes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DeliveryOutcome",
                table: "EmailRecipients",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastAttemptAtUtc",
                table: "EmailRecipients",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SmtpResponseCode",
                table: "EmailRecipients",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SmtpResponseMessage",
                table: "EmailRecipients",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DeliveryOutcome",
                table: "EmailRecipients");

            migrationBuilder.DropColumn(
                name: "LastAttemptAtUtc",
                table: "EmailRecipients");

            migrationBuilder.DropColumn(
                name: "SmtpResponseCode",
                table: "EmailRecipients");

            migrationBuilder.DropColumn(
                name: "SmtpResponseMessage",
                table: "EmailRecipients");
        }
    }
}
