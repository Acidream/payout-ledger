using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Application;

public static class DependencyInjection
{
    /// <summary>
    /// Registers the use cases, with <see cref="FeeSchedule.Default"/> unless a <see cref="FeeSchedule"/>
    /// is registered already. Infrastructure must register an <see cref="IPaymentsStore"/>.
    /// </summary>
    public static IServiceCollection AddPayoutLedgerApplication(this IServiceCollection services)
    {
        services.TryAddSingleton(FeeSchedule.Default);
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<PaymentsService>();
        return services;
    }
}
