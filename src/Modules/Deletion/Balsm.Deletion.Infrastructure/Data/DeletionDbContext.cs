using Balsm.Deletion.Domain.Entities;
using Balsm.Infrastructure.Data;
using Balsm.SharedKernel.Events;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Deletion.Infrastructure.Data;

public sealed class DeletionDbContext(
    DbContextOptions<DeletionDbContext> options,
    IDomainEventDispatcher domainEventDispatcher) : BaseDbContext(options, domainEventDispatcher)
{
    public DbSet<DeletionLog> DeletionLogs { get; set; } = null!;
    public DbSet<DeletionConfirmation> DeletionConfirmations { get; set; } = null!;
    public DbSet<DeletionAudit> DeletionAudits { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("public");
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(DeletionDbContext).Assembly);
        base.OnModelCreating(modelBuilder);
    }
}
