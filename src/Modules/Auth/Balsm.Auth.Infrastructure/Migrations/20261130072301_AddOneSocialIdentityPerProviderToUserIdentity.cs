using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Balsm.Auth.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOneSocialIdentityPerProviderToUserIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Two identities of one provider on a user cannot both stay, and
            // choosing which to drop is not a migration's call: stop and name them.
            migrationBuilder.Sql("""
                DO $$
                DECLARE collisions text;
                BEGIN
                    SELECT string_agg(ids, '; ') INTO collisions
                    FROM (
                        SELECT string_agg(id::text, ', ' ORDER BY id) AS ids
                        FROM public.user_identities
                        WHERE provider <> 'email'
                        GROUP BY user_id, provider
                        HAVING count(*) > 1
                    ) d;
                    IF collisions IS NOT NULL THEN
                        RAISE EXCEPTION 'AddOneSocialIdentityPerProviderToUserIdentity aborted: a user has several identities of one provider; resolve by hand, then rerun. Colliding identity ids: %', collisions;
                    END IF;
                END $$;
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
