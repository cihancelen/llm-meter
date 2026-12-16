namespace LlmMeter.Gateway.Data;

/// <summary>
/// Lets admin changes run one after the other. Each of them checks for conflicts, saves, and then reloads
/// the copy in memory. If two overlapped, the older copy could win, and a key that was just revoked would
/// keep working. A lock in the process is enough because there is only one instance.
/// </summary>
public sealed class OneWriteAtATime : IEndpointFilter, IDisposable
{
    private readonly SemaphoreSlim _turn = new(1);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (HttpMethods.IsGet(context.HttpContext.Request.Method))
        {
            return await next(context);
        }

        await _turn.WaitAsync(context.HttpContext.RequestAborted);
        try
        {
            return await next(context);
        }
        finally
        {
            _turn.Release();
        }
    }

    public void Dispose() => _turn.Dispose();
}
