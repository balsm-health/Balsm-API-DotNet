using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Balsm.Auth.Infrastructure.Migrations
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
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<string>(type: "text", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    provider_subject = table.Column<string>(type: "text", nullable: false),
                    provider_email = table.Column<string>(type: "text", nullable: true),
                    provider_email_verified = table.Column<bool>(type: "boolean", nullable: false),
                    country_code = table.Column<string>(type: "text", nullable: false),
                    given_name = table.Column<string>(type: "text", nullable: true),
                    family_name = table.Column<string>(type: "text", nullable: true),
                    apple_refresh_token_ciphertext = table.Column<byte[]>(type: "bytea", nullable: true),
                    hidden_email = table.Column<bool>(type: "boolean", nullable: false),
                    target_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    target_email = table.Column<string>(type: "text", nullable: true),
                    language = table.Column<string>(type: "text", nullable: true),
                    code_hash = table.Column<string>(type: "text", nullable: true),
                    code_sent_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    codes_sent = table.Column<int>(type: "integer", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    last_attempt_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    consumed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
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
