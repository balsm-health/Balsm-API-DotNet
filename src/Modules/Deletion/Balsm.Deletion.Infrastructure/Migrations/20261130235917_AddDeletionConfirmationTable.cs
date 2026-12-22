using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Balsm.Deletion.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDeletionConfirmationTable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "deletion_confirmation",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    used_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deletion_confirmation", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_deletion_confirmation_token_hash",
                schema: "public",
                table: "deletion_confirmation",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_deletion_confirmation_user_id",
                schema: "public",
                table: "deletion_confirmation",
                column: "user_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "deletion_confirmation",
                schema: "public");
        }
    }
}
