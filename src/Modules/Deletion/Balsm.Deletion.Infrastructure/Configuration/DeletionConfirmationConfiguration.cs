using Balsm.Deletion.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Balsm.Deletion.Infrastructure.Configuration;

public sealed class DeletionConfirmationConfiguration : IEntityTypeConfiguration<DeletionConfirmation>
{
    public void Configure(EntityTypeBuilder<DeletionConfirmation> builder)
    {
        builder.ToTable("deletion_confirmation");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasColumnName("id");
        builder.Property(c => c.UserId).HasColumnName("user_id").IsRequired();
        builder.Property(c => c.TokenHash).HasColumnName("token_hash").HasMaxLength(64).IsRequired();
        builder.Property(c => c.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(c => c.ExpiresAt).HasColumnName("expires_at").IsRequired();
        builder.Property(c => c.UsedAt).HasColumnName("used_at");
        builder.Property(c => c.Language).HasColumnName("language").HasMaxLength(8).IsRequired().HasDefaultValue("en");
        builder.HasIndex(c => c.TokenHash).IsUnique();
        builder.HasIndex(c => c.UserId);
    }
}
