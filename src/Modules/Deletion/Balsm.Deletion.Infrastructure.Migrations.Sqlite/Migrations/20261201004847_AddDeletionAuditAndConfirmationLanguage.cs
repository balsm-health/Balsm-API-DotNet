using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Balsm.Deletion.Infrastructure.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddDeletionAuditAndConfirmationLanguage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "language",
                schema: "public",
                table: "deletion_confirmation",
                type: "TEXT",
                maxLength: 8,
                nullable: false,
                defaultValue: "en");

            migrationBuilder.CreateTable(
                name: "deletion_audit",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    user_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    @event = table.Column<string>(name: "event", type: "TEXT", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deletion_audit", x => x.id);
                    table.CheckConstraint("CK_deletion_audit_event", "event IN ('requested','resent','cancelled','confirmed','expired')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_deletion_audit_user_id_created_at",
                schema: "public",
                table: "deletion_audit",
                columns: new[] { "user_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "deletion_audit",
                schema: "public");

            migrationBuilder.DropColumn(
                name: "language",
                schema: "public",
                table: "deletion_confirmation");
        }
    }
}
