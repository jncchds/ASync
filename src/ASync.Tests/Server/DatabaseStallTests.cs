using ASync.Api.Options;
using ASync.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ASync.Tests.Server;

/// <summary>A database that is slow to answer: more time and kept connections, and jobs that outlive a failed progress save.</summary>
public class DatabaseStallTests
{
    [Fact]
    public void The_connection_string_gets_defaults_for_what_it_does_not_set()
    {
        var plain = new NpgsqlConnectionStringBuilder(DatabaseConnection.WithDefaults("Host=db;Database=async;Username=async;Password=p"));
        Assert.Equal((60, 60, 5), (plain.Timeout, plain.CommandTimeout, plain.MinPoolSize));
        Assert.Equal(("db", "async", "p"), (plain.Host, plain.Database, plain.Password));

        // The default value written out counts as set, also by another name of the setting.
        var set = new NpgsqlConnectionStringBuilder(DatabaseConnection.WithDefaults("Host=db;Timeout=15;CommandTimeout=30;MinPoolSize=0"));
        Assert.Equal((15, 30, 0), (set.Timeout, set.CommandTimeout, set.MinPoolSize));

        Assert.Equal(2, new NpgsqlConnectionStringBuilder(DatabaseConnection.WithDefaults("Host=db;Maximum Pool Size=2")).MinPoolSize);
    }

    [Fact]
    public async Task A_progress_save_that_fails_stops_neither_the_reports_nor_the_job()
    {
        var saves = 0;
        var saved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reporter = new ProgressReporter<string>(p =>
        {
            if (Interlocked.Increment(ref saves) == 1) throw new InvalidOperationException("The operation has timed out");
            saved.TrySetResult(p);
            return Task.CompletedTask;
        }, NullLogger.Instance, default, TimeSpan.FromMilliseconds(5));

        reporter.Report("first");
        while (Volatile.Read(ref saves) == 0) await Task.Delay(5);
        reporter.Report("second");

        Assert.Equal("second", await saved.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
