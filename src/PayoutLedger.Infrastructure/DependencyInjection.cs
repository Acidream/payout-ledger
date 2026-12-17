using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PayoutLedger.Application;
using PayoutLedger.Infrastructure.Persistence;

namespace PayoutLedger.Infrastructure;

public static class DependencyInjection
{
    /// <summary>The default database: SQL Server Express LocalDB, which ships with Visual Studio.</summary>
    public const string LocalDbConnectionString =
        @"Server=(localdb)\MSSQLLocalDB;Database=PayoutLedger;Integrated Security=True;TrustServerCertificate=True";

    /// <summary>Stores everything in a SQL Server database, e.g. <see cref="LocalDbConnectionString"/>.</summary>
    public static IServiceCollection AddPayoutLedgerInfrastructure(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<PaymentsDbContext>(options => options.UseSqlServer(connectionString));
        services.AddScoped<IPaymentsStore, EfPaymentsStore>();
        services.AddScoped<IPayoutInstructions, EfPayoutInstructions>();
        return services;
    }

    /// <summary>
    /// Creates the database and its tables if they do not exist. Fine for a sample; a real app would
    /// use EF Core migrations (<c>dotnet ef migrations add</c>) so the schema can change later.
    /// </summary>
    public static async Task EnsurePayoutLedgerDatabaseAsync(this IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.EnsureCreatedAsync();
    }

    /// <summary>Drops the database. For demos and tests that start from an empty ledger.</summary>
    public static async Task DeletePayoutLedgerDatabaseAsync(this IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.EnsureDeletedAsync();
    }
}
