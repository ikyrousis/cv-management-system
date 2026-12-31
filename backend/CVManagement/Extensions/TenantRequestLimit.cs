using System.Threading.RateLimiting;
using CVManagement.Abstractions;
using CVManagement.Validation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;

namespace CVManagement.Extensions;

/// The request budget of a signed-in tenant: which routes spend it, and what a refusal leaves behind.
internal static class TenantRequestLimit
{
    /// Every route that needs a token, so a new one is covered without anyone thinking of it. The account
    /// routes with a budget of their own, or with none on purpose, are not.
    public static bool Covers(Endpoint? endpoint)
        => endpoint?.Metadata.GetMetadata<IAuthorizeData>() is not null
           && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
           && endpoint.Metadata.GetMetadata<DisableRateLimitingAttribute>() is null
           && PolicyOf(endpoint) is null or RateLimitPolicy.CvUpload or RateLimitPolicy.CvDownload;

    public static string? PolicyOf(Endpoint? endpoint)
        => endpoint?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;

    /// The limiter runs after authorization, so a covered route always has a tenant.
    public static int Tenant(HttpContext context)
        => context.RequestServices.GetRequiredService<ICurrentTenant>().RequireId();

    /// Whether this request was refused because its tenant's budget is spent.
    public static bool Refused(HttpContext context) => context.Items.ContainsKey(typeof(TenantRequestLimit));

    /// Adds Retry-After to a refusal on a covered route. A spent budget also goes to the log, but only
    /// as often as the given limiter allows, so a flood of requests is not a flood of lines.
    public static ValueTask OnRejected(OnRejectedContext rejected, PartitionedRateLimiter<int> warnings)
    {
        var context = rejected.HttpContext;
        if (!Covers(context.GetEndpoint()))
        {
            return ValueTask.CompletedTask;
        }

        // Only the token bucket knows how long the wait is; a concurrency limiter does not.
        var overBudget = rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait);
        var seconds = overBudget ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : RateLimitPolicy.CvTransferRetryAfterSeconds;
        context.Response.Headers.RetryAfter = seconds.ToString();

        if (overBudget)
        {
            context.Items[typeof(TenantRequestLimit)] = true;

            var tenant = Tenant(context);
            if (warnings.AttemptAcquire(tenant).IsAcquired)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(TenantRequestLimit))
                    .LogWarning("Security event: tenant {TenantId} is over its request limit", tenant);
            }
        }

        return ValueTask.CompletedTask;
    }
}
