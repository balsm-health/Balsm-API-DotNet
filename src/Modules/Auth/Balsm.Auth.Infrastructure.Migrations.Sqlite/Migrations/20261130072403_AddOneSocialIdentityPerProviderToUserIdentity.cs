using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Balsm.Auth.Infrastructure.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddOneSocialIdentityPerProviderToUserIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Two identities of one provider on a user cannot both stay, and
            // choosing which to drop is not a migration's call: stop and name
            // them. SQLite raises only from a trigger, so a temp trigger
            // carries the message; it aborts the migration's transaction.
            migrationBuilder.Sql("""
                CREATE TEMP TABLE one_social_identity_collision (message TEXT NOT NULL);
                CREATE TEMP TRIGGER one_social_identity_collision_abort
                BEFORE INSERT ON one_social_identity_collision
                BEGIN
                    SELECT RAISE(ABORT, NEW.message);
                END;
                INSERT INTO one_social_identity_collision (message)
                SELECT message FROM (
                    SELECT 'AddOneSocialIdentityPerProviderToUserIdentity aborted: a user has several identities of one provider; resolve by hand, then rerun. Colliding identity ids: '
                           || group_concat(ids, '; ') AS message
                    FROM (
                        SELECT group_concat(id, ', ') AS ids
                        FROM user_identities
                        WHERE provider <> 'email'
                        GROUP BY user_id, provider
                        HAVING count(*) > 1
                    )
                )
                WHERE message IS NOT NULL;
                DROP TRIGGER one_social_identity_collision_abort;
                DROP TABLE one_social_identity_collision;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_user_identities_user_id_provider",
                schema: "public",
                table: "user_identities",
                columns: new[] { "user_id", "provider" },
                unique: true,
                filter: "provider <> 'email'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_user_identities_user_id_provider",
                schema: "public",
                table: "user_identities");
        }
    }
}
