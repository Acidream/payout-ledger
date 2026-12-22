using System.Net;
using System.Text;
using System.Text.Json;
using PayoutLedger.Stripe;
using Stripe;

namespace PayoutLedger.IntegrationTests.Stripe;

/// <summary>The real gateway, with Stripe's HTTP answers made up: what it takes for a refusal, and the keys it sends.</summary>
public class StripeGatewayTests
{
    [Theory]
    [InlineData(400, null, true)]
    [InlineData(402, "balance_insufficient", true)]
    [InlineData(403, "account_invalid", true)] // the platform may no longer act for the account
    [InlineData(401, null, false)] // the key is wrong or expired
    [InlineData(403, null, false)] // the key lacks a permission
    [InlineData(409, "idempotency_key_in_use", false)]
    [InlineData(424, null, false)]
    [InlineData(429, "rate_limit", false)]
    [InlineData(500, null, false)]
    public async Task Only_an_answer_about_the_request_itself_is_final(int status, string? code, bool final)
    {
        var http = new Answers((_, _) => ((HttpStatusCode)status,
            JsonSerializer.Serialize(new { error = new { message = "No.", type = "invalid_request_error", code } })));

        var error = await Record.ExceptionAsync(() => Gateway(http).FindTransferAsync("po1", default));

        if (final)
            Assert.IsType<StripeRefusedException>(error);
        else
            Assert.IsType<StripeException>(error);
    }

    [Fact]
    public async Task Requests_carry_the_key_they_are_given_and_a_transfer_its_destination()
    {
        var keys = new List<string>();
        var http = new Answers((request, key) =>
        {
            if (key is not null)
                keys.Add(key);
            return (HttpStatusCode.OK, request.Method == HttpMethod.Get
                ? """{"object":"list","has_more":false,"data":[{"id":"tr_1","object":"transfer","amount":9680,"amount_reversed":80,"destination":"acct_m1"}]}"""
                : """{"id":"x_1"}""");
        });
        var gateway = Gateway(http);

        Assert.Equal(new TransferFacts("tr_1", "acct_m1", 9680, 80), await gateway.FindTransferAsync("po1", default));
        await gateway.CreateConnectedPayoutAsync("po1", "acct_m1", 9680, "eur", "po1:2", default);
        await gateway.ReverseTransferAsync("po1", "po1:2", default);

        Assert.Equal(["po1:2:payout", "po1:2:reversal"], keys);
    }

    private static StripeGateway Gateway(HttpMessageHandler http) =>
        new(new StripeClient("sk_test_x", httpClient: new SystemNetHttpClient(new HttpClient(http), maxNetworkRetries: 0)));

    private sealed class Answers(Func<HttpRequestMessage, string?, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Stripe.net makes up a key for a POST sent without one; only a GET has none.
            var key = request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null;
            var (status, body) = answer(request, key);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
