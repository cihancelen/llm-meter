using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using LlmMeter.Gateway.Vertex;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace LlmMeter.Gateway.Proxy;

/// <summary>
/// Handles one metered request: check the budget, forward, copy the answer to the client as it arrives
/// while reading usage from the same bytes, then settle the budget and queue a usage record.
/// </summary>
/// <remarks>
/// There are deliberately no retries. The client's SDK already retries, and repeating a request that
/// may have been processed would pay for it twice.
/// </remarks>
public sealed class MeteredProxy(
    UpstreamClient upstream,
    PriceBook prices,
    BudgetLedger ledger,
    UsageRecorder recorder,
    ShutdownDrain drain,
    TimeProvider clock,
    IOptions<ProxyOptions> options,
    IOptions<VertexOptions> vertex,
    ILogger<MeteredProxy> logger)
{
    public const string RequestIdHeader = "X-Meter-Request-Id";
    private const int BufferSize = 16 * 1024;
    private const long MaxRequestBytes = 50 * 1024 * 1024;

    /// <param name="target">Set for APIs that name the model in the URL.</param>
    public async Task HandleAsync(HttpContext context, MeteredApi api, UrlTarget? target = null)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxRequestBytes;
        }

        var app = context.Features.GetRequiredFeature<AppIdentity>();
        var id = Guid.CreateVersion7();
        context.Response.Headers[RequestIdHeader] = id.ToString();

        if (!upstream.IsConfigured(api.Provider))
        {
            await GatewayError.NotConfigured(api.Provider).WriteAsync(context, api.Provider);
            return;
        }

        if (!Attribution.TryRead(context.Request.Headers, Attribution.UserHeader, out var user)
            || !Attribution.TryRead(context.Request.Headers, Attribution.FeatureHeader, out var feature))
        {
            await new GatewayError(400, "invalid_attribution", $"{Attribution.UserHeader} and {Attribution.FeatureHeader} can have at most {Attribution.MaxLength} characters.")
                .WriteAsync(context, api.Provider);
            return;
        }

        var body = await ReadBodyAsync(context.Request);
        var inspection = RequestInspection.Read(body);
        var model = target?.Model ?? inspection?.Model ?? (api.IsAgentRun ? AgentModelLabel(inspection) : null) ?? api.DefaultModel;
        if (inspection is null || model is not { Length: > 0 and <= UsageRecorder.MaxModelLength } || model.Any(char.IsControl))
        {
            await new GatewayError(400, "invalid_body", "The request must have a JSON object as its body and name a valid model.").WriteAsync(context, api.Provider);
            return;
        }

        if (api.Provider == Provider.Google && VertexRequest.FindForeignProject(body.Span, vertex.Value.Project!) is { } foreign)
        {
            await new GatewayError(403, "project_not_allowed", $"The request refers to a resource of project '{foreign}', which LLM Meter is not configured for.")
                .WriteAsync(context, api.Provider);
            return;
        }

        if (inspection.Background)
        {
            await new GatewayError(400, "background_not_supported", "Background responses finish after the HTTP response, so LLM Meter cannot see their usage.")
                .WriteAsync(context, api.Provider);
            return;
        }

        var exchange = new Exchange(id, api, target?.Path ?? api.Path, target?.Stream ?? inspection.Stream, app, user, feature, model, inspection, clock.GetUtcNow());
        var estimate = api.IsAgentRun
            ? prices.QuoteAgentRun(AgentPlan(exchange), exchange.StartedAt)
            : Price(exchange, EstimateUsage(exchange, ReservedOutputTokens(api, inspection)));
        if (estimate.Status == PricingStatus.Unpriced && options.Value.RejectUnpricedModels == true)
        {
            await new GatewayError(
                400,
                "unpriced_model",
                $"{estimate.UnpricedReason} LLM Meter refuses requests it cannot price. Add the model to Pricing/pricing.json on the gateway, or set Proxy__RejectUnpricedModels=false to allow models without a price.")
                .WriteAsync(context, api.Provider);
            return;
        }

        // A free request cannot overspend a budget, so a used-up budget does not stop it either.
        var owner = new SpendOwner(app.Id, user ?? "", feature ?? "");
        BudgetLedger.Reservation? reservation = null;
        if (!api.IsFree)
        {
            var reserved = await ledger.TryReserveAsync(owner, exchange.Id, exchange.StartedAt, estimate.CostUsd ?? 0m, context.RequestAborted);
            if (reserved.Denial is { } denial)
            {
                exchange.StatusCode = StatusCodes.Status429TooManyRequests;
                exchange.Outcome = RequestOutcome.BudgetBlocked;
                exchange.Note = Describe(denial);
                await FinishAsync(context, exchange, reservation: null, responseComplete: false);
                await BudgetError(denial, exchange).WriteAsync(context, api.Provider);
                return;
            }

            if (reserved.Unavailable)
            {
                exchange.StatusCode = StatusCodes.Status503ServiceUnavailable;
                exchange.Outcome = RequestOutcome.BudgetBlocked;
                exchange.Note = "The budgets could not be checked because the database did not answer.";
                await FinishAsync(context, exchange, reservation: null, responseComplete: false);
                await new GatewayError(503, "budget_unavailable", "LLM Meter could not check the budgets for this request. Try again shortly.")
                {
                    RetryAfter = TimeSpan.FromSeconds(2),
                    ShouldRetry = true,
                }.WriteAsync(context, api.Provider);
                return;
            }

            reservation = reserved.Reservation;
        }

        var forwarded = false;
        try
        {
            await ForwardAsync(context, exchange, body);
            forwarded = true;
        }
        finally
        {
            await FinishAsync(context, exchange, reservation, responseComplete: forwarded);
        }
    }

    private async Task ForwardAsync(HttpContext context, Exchange exchange, ReadOnlyMemory<byte> body)
    {
        var provider = exchange.Api.Provider;
        if (exchange.Api == MeteredApi.ChatCompletions && exchange.App.InjectStreamUsage)
        {
            body = exchange.Inspection.WithStreamUsage(out _);
        }

        // Passing RequestAborted on means a client that hangs up also stops the generation it no longer wants.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, drain.Token);
        cancellation.CancelAfter(options.Value.UpstreamIdleTimeout);

        HttpResponseMessage response;
        try
        {
            response = await upstream.SendAsync(context.Request, provider, exchange.Path, body, cancellation.Token);
        }
        catch (GoogleCredentialException exception)
        {
            logger.LogError("No access token for Google: {Error}", exception.InnerException!.GetType().Name);
            exchange.NeverSent = true;
            exchange.StatusCode = GatewayError.NoGoogleToken.Status;
            exchange.Note = "The gateway could not get a Google access token.";
            await GatewayError.NoGoogleToken.WriteAsync(context, provider);
            return;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            await FailBeforeResponseAsync(context, exchange, exception);
            return;
        }

        using (response)
        {
            exchange.TimeToFirstByte = exchange.Elapsed;
            exchange.StatusCode = (int)response.StatusCode;
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                // The gateway's own key was refused. The provider's message can quote parts of that key, so it stays here.
                logger.LogError("{Provider} rejected the configured credentials", provider);
                exchange.Outcome = RequestOutcome.UpstreamError;
                exchange.Note = "The provider rejected the gateway's credentials.";
                await GatewayError.KeyRejected(provider).WriteAsync(context, provider);
                return;
            }

            UpstreamClient.CopyHead(response, context.Response);
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await CopyBodyAsync(context, exchange, response, cancellation);
        }
    }

    /// <summary>Client first, metering second: each chunk is written and flushed before its usage is looked at.</summary>
    private async Task CopyBodyAsync(HttpContext context, Exchange exchange, HttpResponseMessage response, CancellationTokenSource cancellation)
    {
        var isEventStream = response.Content.Headers.ContentType?.MediaType == "text/event-stream";
        var events = new SseEventSplitter(exchange.Usage.ReadEvent);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var completed = false;
        try
        {
            await context.Response.StartAsync(cancellation.Token);
            await using var source = await response.Content.ReadAsStreamAsync(cancellation.Token);
            int count;
            while ((count = await source.ReadAsync(buffer, cancellation.Token)) > 0)
            {
                cancellation.CancelAfter(options.Value.UpstreamIdleTimeout);
                var chunk = buffer.AsMemory(0, count);
                await context.Response.Body.WriteAsync(chunk, cancellation.Token);
                await context.Response.Body.FlushAsync(cancellation.Token);

                if (isEventStream)
                {
                    events.Push(chunk.Span);
                }
                else
                {
                    exchange.Usage.PushBody(chunk.Span);
                }
            }

            completed = true;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException)
        {
            MarkInterrupted(context, exchange);

            // The status line is long gone. Closing the connection is the only way to tell the client that this is not the end.
            context.Abort();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (isEventStream)
        {
            events.Complete();
            if (completed)
            {
                exchange.Usage.CompleteEvents();
            }
        }
        else if (completed)
        {
            exchange.Usage.CompleteBody();
        }

        exchange.ReceivedStream = isEventStream;
        if (completed)
        {
            var failed = !response.IsSuccessStatusCode || exchange.Usage.SawError;
            exchange.Outcome = failed ? RequestOutcome.UpstreamError : RequestOutcome.Completed;
        }
    }

    private async Task FailBeforeResponseAsync(HttpContext context, Exchange exchange, Exception exception)
    {
        MarkInterrupted(context, exchange);
        if (exchange.Outcome == RequestOutcome.ClientDisconnected)
        {
            exchange.StatusCode = StatusCodes.Status499ClientClosedRequest;
            return;
        }

        // Only a failed connection proves that the provider never saw the request and cannot bill for it.
        exchange.NeverSent = exception is HttpRequestException
        {
            HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError,
        };

        var timedOut = exception is OperationCanceledException;
        exchange.StatusCode = timedOut ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway;
        logger.LogWarning("No answer from {Provider} for request {Id}: {Error}", exchange.Api.Provider, exchange.Id, exception.GetType().Name);
        await new GatewayError(exchange.StatusCode, timedOut ? "provider_timeout" : "provider_unreachable", $"{exchange.Api.Provider.DisplayName} did not answer.") { ShouldRetry = exchange.NeverSent }
            .WriteAsync(context, exchange.Api.Provider);
    }

    private void MarkInterrupted(HttpContext context, Exchange exchange)
    {
        (exchange.Outcome, exchange.Note) = context.RequestAborted.IsCancellationRequested
            ? (RequestOutcome.ClientDisconnected, "The client disconnected before the response ended.")
            : drain.Token.IsCancellationRequested
                ? (RequestOutcome.UpstreamInterrupted, "The gateway shut down before the response ended.")
                : (RequestOutcome.UpstreamInterrupted, "The provider connection ended early or timed out.");
    }

    /// <param name="responseComplete">
    /// The handler wrote everything it will write, so the response can be ended before a settlement's round trip to the
    /// database, and the client does not wait for it.
    /// </param>
    private async Task FinishAsync(HttpContext context, Exchange exchange, BudgetLedger.Reservation? reservation, bool responseComplete)
    {
        var (status, usage) = ResolveUsage(exchange);
        var quote = status switch
        {
            UsageStatus.None => new PriceQuote(PricingStatus.NotBilled, 0m, null, null),
            _ when exchange.Api.IsFree => PriceQuote.Free,
            UsageStatus.Unknown => PriceQuote.Unpriced("The provider may have billed this request, but no usage was received."),
            _ => Price(exchange, usage!),
        };

        // With no known cost the reserved estimate stands, so broken requests still count against budgets.
        var charge = quote.CostUsd ?? reservation?.EstimateUsd ?? 0m;
        // A hold that covers the charge already keeps the budget on the safe side, so the usage record can settle it in
        // its batch. Only a charge above the estimate is settled at once, so that the next request sees it.
        var settlement = reservation is null ? SpendSettlement.Always : SpendSettlement.IfHeld;
        if (reservation is not null && charge > reservation.EstimateUsd)
        {
            if (responseComplete && !context.RequestAborted.IsCancellationRequested)
            {
                try
                {
                    await context.Response.CompleteAsync();
                }
                catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException)
                {
                    // The client is gone. The settlement below matters all the same.
                }
            }

            if (await ledger.TrySettleAsync(reservation, charge))
            {
                settlement = SpendSettlement.Done;
            }
        }
        else if (reservation is not null)
        {
            ledger.MarkFinished(reservation, owner: new SpendOwner(exchange.App.Id, exchange.User ?? "", exchange.Feature ?? ""), exchange.StartedAt, charge);
        }

        var tokens = usage?.Total;
        var reported = usage?.ReportedCostUsd;
        if (reported is { } stated && quote.CostUsd is { } calculated && Math.Abs(stated - calculated) > Math.Max(0.000001m, stated / 100))
        {
            exchange.Note ??= $"The provider stated a cost of ${stated.ToString("0.######", CultureInfo.InvariantCulture)}, which differs from the list price.";
        }

        recorder.Record(new UsageRecord
        {
            Id = exchange.Id,
            AppId = exchange.App.Id,
            UserId = exchange.User,
            Feature = exchange.Feature,
            Provider = exchange.Api.Provider,
            Endpoint = exchange.Api.Name,
            RequestedModel = exchange.Model,
            ServedModel = Truncate(exchange.Usage.Model),
            Streamed = exchange.Stream,
            StartedAt = exchange.StartedAt,
            DurationMs = (int)exchange.Elapsed.TotalMilliseconds,
            TimeToFirstByteMs = (int?)exchange.TimeToFirstByte?.TotalMilliseconds,
            StatusCode = exchange.StatusCode,
            Outcome = exchange.Outcome,
            UsageStatus = status,
            InputTokens = tokens?.Input,
            CachedInputTokens = tokens?.CachedInput,
            CacheWriteTokens = tokens?.CacheWriteShort + tokens?.CacheWriteLong,
            OutputTokens = tokens?.Output,
            ReasoningTokens = tokens?.Reasoning,
            PricingStatus = quote.Status,
            CostUsd = quote.CostUsd,
            ProviderReportedCostUsd = reported,
            BudgetChargeUsd = charge,
            PriceSnapshot = quote.Snapshot,
            Note = exchange.Note ?? quote.UnpricedReason ?? quote.Note,
        }, settlement);
    }

    private PriceQuote Price(Exchange exchange, ProviderUsage usage) => exchange.Api.IsFree ? PriceQuote.Free : prices.Quote(
        exchange.Api.Provider,
        usage with
        {
            NonGlobal = exchange.Api.Provider == Provider.Google && !vertex.Value.IsGlobal,

            // The response's own statement wins; before the call, and if it says nothing, the request's choice counts.
            SearchContext = usage.SearchContext ?? exchange.Inspection.SearchContextSize,
            Effort = usage.Effort ?? AgentEffort.Name(exchange.Inspection.Effort),
            SearchType = usage.SearchType ?? exchange.Inspection.SearchType,
        },
        exchange.StartedAt);

    private static (UsageStatus Status, ProviderUsage? Usage) ResolveUsage(Exchange exchange)
    {
        if (exchange.Outcome == RequestOutcome.BudgetBlocked || exchange.NeverSent)
        {
            return (UsageStatus.None, null);
        }

        if (exchange.Usage.Reported is { } reported)
        {
            return (UsageStatus.Reported, reported);
        }

        if (exchange.TimeToFirstByte is not null && exchange.StatusCode is < 200 or > 299)
        {
            return (UsageStatus.None, null);
        }

        if (!exchange.ReceivedStream)
        {
            return (UsageStatus.Unknown, null);
        }

        if (exchange.Api.IsAgentRun)
        {
            // Text length says nothing about the searches, fetches and sandbox time of the run.
            exchange.Note ??= "The run ended without usage, so its tool calls and tokens are not known.";
            return (UsageStatus.Unknown, null);
        }

        // The stream ended without final usage. What was generated up to here was streamed, so its length is a fair guess.
        exchange.Note ??= "The stream contained no usage, so tokens are estimated from its length.";
        var output = (long)Math.Ceiling(exchange.Usage.ObservedOutputChars / exchange.Api.BytesPerToken);
        return (UsageStatus.Estimated, EstimateUsage(exchange, output));
    }

    private static ProviderUsage EstimateUsage(Exchange exchange, long outputTokens)
    {
        var input = exchange.Usage.EarlyInput ?? new TokenCounts(Input: Math.Min(exchange.Inspection.EstimateInputTokens(exchange.Api.BytesPerToken), exchange.Api.MaxInputTokens));
        return new ProviderUsage([new ModelCall(exchange.Usage.Model ?? exchange.Model, input with { Output = outputTokens })]);
    }

    /// <summary>What a record shows as the requested model when an effort level or profile chooses it.</summary>
    private static string? AgentModelLabel(RequestInspection? inspection) => inspection switch
    {
        null => null,
        { Models: [var first, ..] } => first,
        { Effort: { } effort } => $"effort:{effort}",
        { HasProfile: true } => "profile",
        _ => null,
    };

    private AgentRunPlan AgentPlan(Exchange exchange)
    {
        var inspection = exchange.Inspection;
        var models = inspection.Model is { } model ? [model] : inspection.Models;
        return new AgentRunPlan(
            models,
            inspection.Effort,
            inspection.HasProfile,
            inspection.ServiceTier,
            inspection.MaxSteps,
            inspection.Tools,
            inspection.SearchType,
            InputTokens: inspection.EstimateInputTokens(exchange.Api.BytesPerToken),
            OutputTokens: options.Value.MaxReservedOutputTokens,
            MaxOutputTokens: inspection.MaxOutputTokens,
            StepCap: options.Value.MaxReservedAgentSteps);
    }

    private long ReservedOutputTokens(MeteredApi api, RequestInspection inspection) =>
        !api.GeneratesText ? 0 : Math.Clamp(inspection.MaxOutputTokens ?? long.MaxValue, 0, options.Value.MaxReservedOutputTokens);

    private static GatewayError BudgetError(BudgetDenial denial, Exchange exchange) => denial.IsExhausted
        ? new GatewayError(429, "budget_exceeded", $"{Describe(denial)} It resets at {denial.ResetsAt:yyyy-MM-dd HH:mm} UTC.")
        {
            RetryAfter = denial.ResetsAt - exchange.StartedAt,
        }
        : new GatewayError(429, "budget_reserved", $"{Describe(denial)} Try again when one of them has finished.")
        {
            RetryAfter = TimeSpan.FromSeconds(2),
            ShouldRetry = true,
        };

    private static string Describe(BudgetDenial denial)
    {
        var subject = denial.Budget.Scope switch
        {
            BudgetScope.App => "this app",
            var scope when denial.Subject.Length == 0 => $"requests without a {scope.ToString().ToLowerInvariant()}",
            var scope => $"{scope.ToString().ToLowerInvariant()} '{denial.Subject}'",
        };
        var budget = $"{denial.Budget.Period} budget of ${denial.Budget.LimitUsd.ToString("0.00##", CultureInfo.InvariantCulture)} for {subject}";
        return denial.IsExhausted ? $"{budget} is used up." : $"{budget} is fully reserved by requests still running.";
    }

    private static string? Truncate(string? model) =>
        model?.Length > UsageRecorder.MaxModelLength ? model[..UsageRecorder.MaxModelLength] : model;

    private static async Task<ReadOnlyMemory<byte>> ReadBodyAsync(HttpRequest request)
    {
        // The header is only a claim, so it may suggest a buffer size but not a huge one.
        var buffer = new MemoryStream((int)Math.Min(request.ContentLength ?? 0, 1024 * 1024));
        await request.Body.CopyToAsync(buffer, request.HttpContext.RequestAborted);
        return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    }

    /// <summary>Everything learned about one request between arrival and its usage record.</summary>
    private sealed class Exchange(
        Guid id, MeteredApi api, string path, bool stream, AppIdentity app, string? user, string? feature, string model, RequestInspection inspection, DateTimeOffset startedAt)
    {
        private readonly long _startTimestamp = Stopwatch.GetTimestamp();

        public Guid Id => id;
        public MeteredApi Api => api;
        public string Path => path;
        public bool Stream => stream;
        public AppIdentity App => app;
        public string? User => user;
        public string? Feature => feature;
        public string Model => model;
        public RequestInspection Inspection => inspection;
        public DateTimeOffset StartedAt => startedAt;
        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_startTimestamp);
        public UsageReader Usage { get; } = api.CreateUsageReader();

        public TimeSpan? TimeToFirstByte { get; set; }
        public int StatusCode { get; set; }
        public RequestOutcome Outcome { get; set; } = RequestOutcome.UpstreamInterrupted;
        public bool NeverSent { get; set; }
        public bool ReceivedStream { get; set; }
        public string? Note { get; set; }
    }
}
