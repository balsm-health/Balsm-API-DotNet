using Balsm.Auth.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Balsm.Auth.Infrastructure.Configuration;

public sealed class ReauthChallengeConfiguration : IEntityTypeConfiguration<ReauthChallenge>
{
    public void Configure(EntityTypeBuilder<ReauthChallenge> builder)
    {
        builder.ToTable("reauth_challenge");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.UserId).HasColumnName("user_id").IsRequired();
        builder.Property(x => x.CodeHash).HasColumnName("code_hash").IsRequired();
        builder.Property(x => x.ExpiresAt).HasColumnName("expires_at").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.ConsumedAt).HasColumnName("consumed_at");
        builder.Property(x => x.Attempts).HasColumnName("attempts").IsRequired();

        // Verify looks up the account's latest unconsumed code.
        builder.HasIndex(x => new { x.UserId, x.ConsumedAt });
    }
}
