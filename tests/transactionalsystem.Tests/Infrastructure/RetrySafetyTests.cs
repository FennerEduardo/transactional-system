using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.Registry;
using transactionalsystem.Infrastructure.Resilience;
using Xunit;

namespace transactionalsystem.Tests.Infrastructure;

public class RetrySafetyTests
{
    [Theory]
    [InlineData("GET", false, true)]
    [InlineData("PUT", false, true)]
    [InlineData("DELETE", false, true)]
    [InlineData("POST", false, false)]
    [InlineData("PATCH", false, false)]
    [InlineData("POST", true, true)]
    public void Repeats_only_requests_that_are_safe_to_repeat(string method, bool withKey, bool expected)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), "http://core/payments");
        if (withKey) request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(expected, RetrySafety.IsRetrySafe(request));
    }

    [Fact]
    public void Never_repeats_a_request_it_cannot_see() => Assert.False(RetrySafety.IsRetrySafe(null));

    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Seen;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            Seen = RetrySafety.Current.Value;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task The_handler_shows_the_request_to_the_inner_resilience_handler()
    {
        var inner = new Capture();
        using var client = new HttpClient(new RetrySafetyHandler { InnerHandler = inner });
        var request = new HttpRequestMessage(HttpMethod.Post, "http://core/payments");
        await client.SendAsync(request);
        Assert.Same(request, inner.Seen);
        Assert.Null(RetrySafety.Current.Value);
    }

    private static ResiliencePipeline Pipeline()
    {
        var services = new ServiceCollection().AddLogging().AddCustomResiliencePipelines().BuildServiceProvider();
        return services.GetRequiredService<ResiliencePipelineProvider<string>>().GetPipeline("default-http-pipeline");
    }

    private static async Task<int> AttemptsFor(HttpRequestMessage request)
    {
        var attempts = 0;
        var context = ResilienceContextPool.Shared.Get();
        context.Properties.Set(RetrySafety.RequestKey, request);
        try
        {
            await Pipeline().ExecuteAsync(_ =>
            {
                attempts++;
                if (attempts == 1) throw new HttpRequestException("core unavailable");
                return ValueTask.CompletedTask;
            }, context);
        }
        catch (HttpRequestException) { }
        finally { ResilienceContextPool.Shared.Return(context); }
        return attempts;
    }

    [Fact]
    public async Task A_payment_without_idempotency_key_is_not_retried()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "http://core/payments");
        Assert.Equal(1, await AttemptsFor(request));
    }

    [Fact]
    public async Task A_payment_with_idempotency_key_is_retried()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "http://core/payments");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(2, await AttemptsFor(request));
    }
}
