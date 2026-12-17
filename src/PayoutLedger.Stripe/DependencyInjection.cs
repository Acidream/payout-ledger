using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Stripe;

namespace PayoutLedger.Stripe;

public static class DependencyInjection
{
    /// <summary>
    /// Registers the Stripe integration: the gateway (Stripe.net, unless an <see cref="IStripeGateway"/>
    /// is registered already, as tests do), event handling, the outbox runner, reconciliation, and,
    /// with <paramref name="runJobs"/>, the jobs that run them. Call <see cref="StripeOptions.Validate"/> first.
    /// </summary>
    public static IServiceCollection AddPayoutLedgerStripe(this IServiceCollection services, StripeOptions options, bool runJobs = true)
    {
        services.AddLogging();
        services.AddSingleton(options);
        services.TryAddSingleton<IStripeGateway>(_ => new StripeGateway(new StripeClient(options.SecretKey)));
        services.AddScoped<StripeEventHandler>();
        services.AddScoped<StripeEventProcessor>();
        services.AddScoped<StripeWebhook>();
        services.AddScoped<PayoutInstructionRunner>();
        services.AddScoped<StripeReconciler>();
        services.AddScoped<StripeCommands>();

        if (runJobs)
        {
            services.AddHostedService<OutboxJob>();
            services.AddHostedService<SettleJob>();
            services.AddHostedService<PayoutJob>();
            services.AddHostedService<ReconcileJob>();
        }
        return services;
    }
}
