using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Application;

public static class DependencyInjection
{
    /// <summary>Registers the use cases. Infrastructure must register an <see cref="IPaymentsStore"/>.</summary>
    public static IServiceCollection AddPayoutLedgerApplication(this IServiceCollection services, FeeSchedule? fees = null)
    {
        services.AddSingleton(fees ?? FeeSchedule.Default);
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<PaymentsService>();
        return services;
    }
}
