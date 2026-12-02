using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmtpEngine.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRateLimitBuckets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RateLimitBuckets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SmtpConfigurationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WindowMinuteUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RequestCount = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RateLimitBuckets", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RateLimitBuckets_SmtpConfigurationId_WindowMinuteUtc",
                table: "RateLimitBuckets",
                columns: new[] { "SmtpConfigurationId", "WindowMinuteUtc" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RateLimitBuckets");
        }
    }
}
