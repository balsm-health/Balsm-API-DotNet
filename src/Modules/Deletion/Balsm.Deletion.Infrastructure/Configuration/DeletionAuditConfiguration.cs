using Balsm.Deletion.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Balsm.Deletion.Infrastructure.Configuration;

public sealed class DeletionAuditConfiguration : IEntityTypeConfiguration<DeletionAudit>
{
    public void Configure(EntityTypeBuilder<DeletionAudit> builder)
    {
        builder.ToTable("deletion_audit", t => t.HasCheckConstraint("CK_deletion_audit_event",
            "event IN ('requested','resent','cancelled','confirmed','expired')"));
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).HasColumnName("id");
        builder.Property(a => a.UserId).HasColumnName("user_id").IsRequired();
        builder.Property(a => a.Event).HasColumnName("event").HasMaxLength(16).IsRequired();
        builder.Property(a => a.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.HasIndex(a => new { a.UserId, a.CreatedAt });
    }
}
