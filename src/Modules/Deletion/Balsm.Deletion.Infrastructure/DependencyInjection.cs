using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Jobs;
using Balsm.Infrastructure.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Balsm.Deletion.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddDeletionInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var dbOptions = configuration
            .GetSection("CloudDatabase")
            .Get<DatabaseOptions>() ?? new DatabaseOptions { Provider = "postgresql", ConnectionString = string.Empty };

        services.AddDbContext<DeletionDbContext>(options =>
            options.ConfigureDatabase(dbOptions, sqliteMigrationsAssembly: "Balsm.Deletion.Infrastructure.Migrations.Sqlite"));

        services.AddScoped<DbContext>(sp => sp.GetRequiredService<DeletionDbContext>());
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(DependencyInjection).Assembly));

        services.AddScoped(sp => new Services.AccountPurger(
            sp, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Services.AccountPurger>>()));
        services.AddScoped<Services.IDeletionConfirmationMailer, Services.DeletionConfirmationMailer>();
        services.AddScoped<Services.DeletionStatusReader>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddDeletionOptions(configuration);
        services.AddHostedService<DeletionPurgeJob>();

        return services;
    }
}
