// --------------------------------------------------------------------------
// Polly v8 (Polly.Core) Resilience Pipeline Builders
// --------------------------------------------------------------------------
using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace transactionalsystem.Infrastructure.Resilience
{
    /// <summary>Which requests a retry may repeat without a second side effect (a duplicated debit).</summary>
    public static class RetrySafety
    {
        /// <summary>Set it on the ResilienceContext before executing the pipeline: context.Properties.Set(RetrySafety.RequestKey, request).</summary>
        public static readonly ResiliencePropertyKey<HttpRequestMessage> RequestKey = new("ghk.http-request");

        public static bool IsRetrySafe(HttpRequestMessage? request)
        {
            if (request is null) return false;
            var method = request.Method;
            if (method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options
                || method == HttpMethod.Put || method == HttpMethod.Delete) return true;
            return request.Headers.Contains("Idempotency-Key");
        }

        public static HttpRequestMessage? RequestOf(ResilienceContext context) =>
            context.Properties.TryGetValue(RequestKey, out var request) ? request : Current.Value;

        /** The request an HttpClient is sending, set by RetrySafetyHandler around its inner handlers (the resilience handler). */
        public static readonly System.Threading.AsyncLocal<HttpRequestMessage?> Current = new();
    }

    /// <summary>
    /// Register it before the resilience handler (outermost) so its retry predicate can see the request even when the
    /// attempt failed with an exception and there is no response: http.AddHttpMessageHandler(() => new RetrySafetyHandler()).
    /// </summary>
    public sealed class RetrySafetyHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            var previous = RetrySafety.Current.Value;
            RetrySafety.Current.Value = request;
            try { return await base.SendAsync(request, cancellationToken); }
            finally { RetrySafety.Current.Value = previous; }
        }
    }

    public static class ResiliencePipelineExtensions
    {
        public static IServiceCollection AddCustomResiliencePipelines(this IServiceCollection services)
        {
            services.AddResiliencePipeline("default-http-pipeline", (builder, context) =>
            {
                var logger = context.ServiceProvider.GetRequiredService<ILogger<ResiliencePipelineBuilder>>();

                builder
                    // 1. Retry: exponential backoff + jitter, only for requests that are safe to repeat
                    .AddRetry(new RetryStrategyOptions
                    {
                        ShouldHandle = args => ValueTask.FromResult(
                            args.Outcome.Exception is HttpRequestException or TimeoutRejectedException
                            && RetrySafety.IsRetrySafe(RetrySafety.RequestOf(args.Context))),
                        MaxRetryAttempts = 4,
                        Delay = TimeSpan.FromSeconds(2),
                        BackoffType = DelayBackoffType.Exponential,
                        UseJitter = true,
                        OnRetry = args =>
                        {
                            logger.LogWarning("Retry #{Attempt} after error: {Message}", args.AttemptNumber, args.Outcome.Exception?.Message);
                            return ValueTask.CompletedTask;
                        }
                    })
                    // 2. Circuit Breaker Pipeline
                    .AddCircuitBreaker(new CircuitBreakerStrategyOptions
                    {
                        ShouldHandle = new PredicateBuilder().Handle<HttpRequestException>(),
                        FailureRatio = 0.5,
                        SamplingDuration = TimeSpan.FromSeconds(10),
                        MinimumThroughput = 8,
                        BreakDuration = TimeSpan.FromSeconds(30),
                        OnOpened = args =>
                        {
                            logger.LogError("Circuit Breaker OPEN for {Duration}s", args.BreakDuration.TotalSeconds);
                            return ValueTask.CompletedTask;
                        },
                        OnClosed = args =>
                        {
                            logger.LogInformation("Circuit Breaker CLOSED / Operational");
                            return ValueTask.CompletedTask;
                        }
                    })
                    // 3. Timeout Pipeline (Per Request Deadline)
                    .AddTimeout(TimeSpan.FromSeconds(10));
            });

            return services;
        }
    }
}
