using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PayoutLedger.Application;

namespace PayoutLedger.Stripe;

/// <summary>
/// Runs <see cref="RunAsync"/> at once and then every <c>interval</c>, each time in a scope of its own.
/// One host instance runs the jobs: what they do is idempotent, but nothing shares the work between instances.
/// </summary>
internal abstract class PeriodicJob(IServiceScopeFactory scopes, TimeSpan interval, ILogger logger) : BackgroundService
{
    protected abstract Task RunAsync(IServiceProvider services, CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await RunAsync(scope.ServiceProvider, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "{Job} failed; it runs again in {Interval}", GetType().Name, interval);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>Carries out payout instructions at Stripe.</summary>
internal sealed class OutboxJob(IServiceScopeFactory scopes, StripeOptions options, ILogger<OutboxJob> logger)
    : PeriodicJob(scopes, options.OutboxInterval, logger)
{
    protected override async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var runner = services.GetRequiredService<PayoutInstructionRunner>();
        while (await runner.RunDueAsync(cancellationToken) > 0)
        {
        }
    }
}

/// <summary>Settles payments whose money Stripe has made available.</summary>
internal sealed class SettleJob(IServiceScopeFactory scopes, StripeOptions options, ILogger<SettleJob> logger)
    : PeriodicJob(scopes, options.SettleInterval, logger)
{
    protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<PaymentsService>().SettleDuePaymentsAsync(cancellationToken);
}

/// <summary>The daily payout run. It starts more often, but a payout's id names the day, so each merchant is paid at most once a day.</summary>
internal sealed class PayoutJob(IServiceScopeFactory scopes, StripeOptions options, TimeProvider clock, ILogger<PayoutJob> logger)
    : PeriodicJob(scopes, options.PayoutInterval, logger)
{
    protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<PaymentsService>()
            .PayOutAllMerchantsAsync(DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), cancellationToken);
}

internal sealed class ReconcileJob(IServiceScopeFactory scopes, StripeOptions options, ILogger<ReconcileJob> logger)
    : PeriodicJob(scopes, options.ReconcileInterval, logger)
{
    protected override Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<StripeReconciler>().RunAsync(cancellationToken);
}
