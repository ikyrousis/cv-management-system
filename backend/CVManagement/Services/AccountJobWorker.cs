using CVManagement.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CVManagement.Services;

/// Runs account jobs one at a time, in the order they were accepted, so a resend sent right after a
/// registration finds the account. A job that keeps failing is dropped, and the person registers
/// again. On shutdown the waiting jobs get DrainLimit to finish.
///
/// Its log lines carry a count or an exception type only. The exception itself is never passed on,
/// because a database error can quote the lookup digest.
internal sealed class AccountJobWorker : BackgroundService
{
    internal const int MaxAttempts = 3;

    private readonly BoundedAccountJobQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<AccountJobWorker> _logger;

    public AccountJobWorker(BoundedAccountJobQueue queue, IServiceScopeFactory scopes, ILogger<AccountJobWorker> logger)
    {
        _queue = queue;
        _scopes = scopes;
        _logger = logger;
    }

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// Must stay well below the api service's stop_grace_period in docker-compose.yml, after which
    /// Docker kills the process.
    internal TimeSpan DrainLimit { get; init; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var deadline = new CancellationTokenSource();
        using var stopping = stoppingToken.Register(() => deadline.CancelAfter(DrainLimit));
        var dropped = 0;

        try
        {
            while (await _queue.WaitToReadAsync(stoppingToken))
            {
                dropped += await RunWaitingAsync(deadline.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown: finish what was accepted, accept nothing more.
        }

        _queue.Close();
        dropped += await RunWaitingAsync(deadline.Token);
        while (_queue.TryRead(out _))
        {
            dropped++;
        }

        if (dropped > 0)
        {
            _logger.LogWarning("Shutdown dropped {Count} account job(s) that had not finished.", dropped);
        }
    }

    /// Returns how many jobs the deadline cut off.
    private async Task<int> RunWaitingAsync(CancellationToken deadline)
    {
        while (!deadline.IsCancellationRequested && _queue.TryRead(out var job))
        {
            if (!await RunAsync(job!, deadline))
            {
                return 1;
            }
        }

        return 0;
    }

    /// False only when the deadline interrupted the job.
    private async Task<bool> RunAsync(AccountJob job, CancellationToken deadline)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // A fresh scope per attempt: a context that failed once still tracks the failed rows.
                await using var scope = _scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IAccountJobHandler>().HandleAsync(job, deadline);
                return true;
            }
            catch (Exception) when (deadline.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (attempt == MaxAttempts)
            {
                _logger.LogWarning("An account job failed {Attempts} times and was dropped ({ExceptionType}).",
                    attempt, ex.GetType().Name);
                return true;
            }
            catch (Exception)
            {
                // Tried again below.
            }

            try
            {
                await Task.Delay(RetryDelay * attempt, deadline);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }
}
