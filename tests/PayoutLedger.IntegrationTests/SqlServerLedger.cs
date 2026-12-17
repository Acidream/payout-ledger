using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using PayoutLedger.Application;
using PayoutLedger.Infrastructure;
using PayoutLedger.Infrastructure.Persistence;

namespace PayoutLedger.IntegrationTests;

/// <summary>
/// A fresh SQL Server database per test, wired up exactly like the app. LocalDB by default; set
/// PAYOUT_LEDGER_TEST_DB to a connection string for another server (its database name is replaced).
/// </summary>
public sealed class SqlServerLedger(Action<IServiceCollection>? configure = null) : IAsyncLifetime
{
    private ServiceProvider _services = null!;

    /// <summary>The test database, for checks that go around the app straight to SQL.</summary>
    public string ConnectionString { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var connectionString = ConnectionString = new SqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("PAYOUT_LEDGER_TEST_DB") ?? Infrastructure.DependencyInjection.LocalDbConnectionString)
        {
            InitialCatalog = $"PayoutLedgerTest_{Guid.NewGuid():N}",
        }.ConnectionString;

        var services = new ServiceCollection()
            .AddPayoutLedgerApplication()
            .AddPayoutLedgerInfrastructure(connectionString);
        configure?.Invoke(services);
        _services = services.BuildServiceProvider();
        await _services.EnsurePayoutLedgerDatabaseAsync();
    }

    /// <summary>Runs <paramref name="use"/> in its own scope (own DbContext), like one request.</summary>
    public async Task<T> Run<T>(Func<PaymentsService, Task<T>> use)
    {
        await using var scope = _services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<PaymentsService>());
    }

    public Task Run(Func<PaymentsService, Task> use) => Run(async s => { await use(s); return 0; });

    /// <summary>Runs <paramref name="use"/> on the database context, to look at tables the use cases do not show (e.g. the outbox).</summary>
    public async Task<T> RunDb<T>(Func<PaymentsDbContext, Task<T>> use)
    {
        await using var scope = _services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<PaymentsDbContext>());
    }

    /// <summary>The services the app is wired with, for tests of what runs beside the use cases.</summary>
    public IServiceProvider Services => _services;

    /// <summary>Runs <paramref name="use"/> on the store itself, in its own scope, for races the use cases avoid.</summary>
    public async Task<T> RunStore<T>(Func<IPaymentsStore, Task<T>> use)
    {
        await using var scope = _services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<IPaymentsStore>());
    }

    public async Task DisposeAsync()
    {
        await _services.DeletePayoutLedgerDatabaseAsync();
        await _services.DisposeAsync();
    }
}
