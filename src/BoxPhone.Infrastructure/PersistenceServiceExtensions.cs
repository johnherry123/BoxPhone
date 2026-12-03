// ===========================================================================
// BoxPhone.Infrastructure - PersistenceServiceExtensions
// SQLite + EF Core registration (WAL interceptor applied on every connection open).
// ===========================================================================
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using BoxPhone.Infrastructure.Persistence;

namespace BoxPhone.Infrastructure;

public static class PersistenceServiceExtensions
{
    public static IServiceCollection AddBoxPhonePersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var sqliteWalInterceptor = new SqliteWalInterceptor();
        services.AddDbContext<BoxPhoneDbContext>(opts =>
            opts.UseSqlite(
                    configuration.GetConnectionString("Default") ?? "Data Source=boxphone.db",
                    sql => sql.CommandTimeout(30))
                .AddInterceptors(sqliteWalInterceptor));
        services.AddSingleton<DatabaseMaintenanceService>();
        return services;
    }
}
