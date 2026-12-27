using CVManagement.Abstractions;
using CVManagement.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The account job worker, executed in-process: order, retries, what a shutdown finishes and what it
/// drops, and that no line it writes says anything about an account.
public sealed class AccountJobWorkerTests
{
    private const string Secret = "someone@example.invalid";

    [Fact]
    public async Task AJobThatFailsAndThenWorks_IsRunAgain_BeforeTheNextOne()
    {
        var failures = 2;
        var run = new List<AccountJob>();
        var host = new Host(job =>
        {
            run.Add(job);
            return failures-- > 0 ? throw new InvalidOperationException(Secret) : Task.CompletedTask;
        });
        var first = Job();
        var second = Job();
        host.Queue.TryEnqueue(first);
        host.Queue.TryEnqueue(second);

        await host.RunToEndAsync(() => run.Count == 4);

        Assert.Equal([first, first, first, second], run);
        Assert.Empty(host.Log.Lines);
    }

    [Fact]
    public async Task AJobThatKeepsFailing_IsDroppedWithOneLineAboutNobody_AndTheNextStillRuns()
    {
        var bad = Job();
        var good = Job();
        var goodRan = false;
        var host = new Host(job =>
        {
            goodRan |= job == good;
            return job == bad ? throw new InvalidOperationException(Secret, new Exception(Secret)) : Task.CompletedTask;
        });
        host.Queue.TryEnqueue(bad);
        host.Queue.TryEnqueue(good);

        await host.RunToEndAsync(() => goodRan);

        Assert.Equal("An account job failed 3 times and was dropped (InvalidOperationException).", Assert.Single(host.Log.Lines));
    }

    [Fact]
    public async Task Shutdown_FinishesTheWaitingJobs_AndAcceptsNoMore()
    {
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var finished = 0;
        var host = new Host(async _ =>
        {
            started.TrySetResult();
            await release.Task;
            finished++;
        });
        for (var i = 0; i < 3; i++)
        {
            host.Queue.TryEnqueue(Job());
        }

        await host.Worker.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = host.Worker.StopAsync(CancellationToken.None);
        release.SetResult();
        await stopping;

        Assert.Equal(3, finished);
        Assert.False(host.Queue.TryEnqueue(Job()));
        Assert.Empty(host.Log.Lines);
    }

    [Fact]
    public async Task Shutdown_PastItsLimit_DropsTheRestAndLogsOnlyHowMany()
    {
        var started = new TaskCompletionSource();
        var host = new Host(async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }, drainLimit: TimeSpan.FromMilliseconds(100));
        for (var i = 0; i < 3; i++)
        {
            host.Queue.TryEnqueue(Job());
        }

        await host.Worker.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Shutdown dropped 3 account job(s) that had not finished.", Assert.Single(host.Log.Lines));
    }

    [Fact]
    public void AJob_PrintsNothingItCarries()
    {
        Assert.DoesNotContain(Secret, Job().ToString());
        Assert.DoesNotContain("password-hash", Job().ToString());
    }

    private static RegisterAccountJob Job() => new(Secret, [1, 2, 3], "password-hash");

    private sealed class Host
    {
        public Host(Func<AccountJob, Task> handle) : this((job, _) => handle(job), TimeSpan.FromSeconds(5))
        {
        }

        public Host(Func<AccountJob, CancellationToken, Task> handle, TimeSpan drainLimit)
        {
            var services = new ServiceCollection()
                .AddScoped<IAccountJobHandler>(_ => new Handler(handle))
                .BuildServiceProvider();
            Worker = new AccountJobWorker(Queue, services.GetRequiredService<IServiceScopeFactory>(), Log)
            {
                RetryDelay = TimeSpan.FromMilliseconds(5),
                DrainLimit = drainLimit,
            };
        }

        public BoundedAccountJobQueue Queue { get; } = new(8);
        public CollectingLogger Log { get; } = new();
        public AccountJobWorker Worker { get; }

        public async Task RunToEndAsync(Func<bool> done)
        {
            await Worker.StartAsync(CancellationToken.None);
            for (var deadline = DateTime.UtcNow.AddSeconds(5); !done() && DateTime.UtcNow < deadline;)
            {
                await Task.Delay(10);
            }

            await Worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed class Handler(Func<AccountJob, CancellationToken, Task> handle) : IAccountJobHandler
    {
        public Task HandleAsync(AccountJob job, CancellationToken cancellationToken) => handle(job, cancellationToken);
    }

    /// Everything a sink could print: the rendered line and the exception, if one was passed along.
    private sealed class CollectingLogger : ILogger<AccountJobWorker>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception) + exception);
    }
}
