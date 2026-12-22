using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Balsm.Auth.Infrastructure.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddSocialLinkTicketTable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "social_link_ticket",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    token_hash = table.Column<string>(type: "TEXT", nullable: false),
                    provider = table.Column<string>(type: "TEXT", nullable: false),
                    provider_subject = table.Column<string>(type: "TEXT", nullable: false),
                    provider_email = table.Column<string>(type: "TEXT", nullable: true),
                    provider_email_verified = table.Column<bool>(type: "INTEGER", nullable: false),
                    country_code = table.Column<string>(type: "TEXT", nullable: false),
                    given_name = table.Column<string>(type: "TEXT", nullable: true),
                    family_name = table.Column<string>(type: "TEXT", nullable: true),
                    apple_refresh_token_ciphertext = table.Column<byte[]>(type: "BLOB", nullable: true),
                    hidden_email = table.Column<bool>(type: "INTEGER", nullable: false),
                    target_user_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    target_email = table.Column<string>(type: "TEXT", nullable: true),
                    language = table.Column<string>(type: "TEXT", nullable: true),
                    code_hash = table.Column<string>(type: "TEXT", nullable: true),
                    code_sent_at = table.Column<DateTime>(type: "TEXT", nullable: true),
                    codes_sent = table.Column<int>(type: "INTEGER", nullable: false),
                    attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    last_attempt_at = table.Column<DateTime>(type: "TEXT", nullable: true),
                    created_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    expires_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    consumed_at = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_social_link_ticket", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_social_link_ticket_expires_at",
                schema: "public",
                table: "social_link_ticket",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_social_link_ticket_target_user_id_last_attempt_at",
                schema: "public",
                table: "social_link_ticket",
                columns: new[] { "target_user_id", "last_attempt_at" });

            migrationBuilder.CreateIndex(
                name: "IX_social_link_ticket_token_hash",
                schema: "public",
                table: "social_link_ticket",
                column: "token_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "social_link_ticket",
                schema: "public");
        }
    }
}
