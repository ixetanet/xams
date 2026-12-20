using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Xams.Core.Tests.Infrastructure;

/// <summary>
/// Records the SQL that test contexts execute within the current async flow, between Start and Dispose.
/// </summary>
public sealed class CommandLog : IDisposable
{
    internal static readonly DbCommandInterceptor Interceptor = new Recorder();
    private static readonly AsyncLocal<CommandLog?> Current = new();
    private readonly ConcurrentQueue<LoggedCommand> _commands = new();

    private CommandLog()
    {
    }

    public IReadOnlyList<string> Commands => _commands.Select(x => x.Text).ToList();

    /// <summary>
    /// The commands with their parameter counts.
    /// </summary>
    public IReadOnlyList<LoggedCommand> Executed => _commands.ToList();

    public static CommandLog Start()
    {
        var log = new CommandLog();
        Current.Value = log;
        return log;
    }

    public void Dispose()
    {
        Current.Value = null;
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        private static void Record(DbCommand command, bool isAsync)
        {
            Current.Value?._commands.Enqueue(
                new LoggedCommand(command.CommandText, command.Parameters.Count, isAsync));
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command, false);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record(command, true);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Record(command, false);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command, true);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result)
        {
            Record(command, false);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command, true);
            return ValueTask.FromResult(result);
        }
    }
}

public sealed record LoggedCommand(string Text, int ParameterCount, bool IsAsync)
{
    /// <summary>
    /// Whether this is a query reading the table, in either quoting style.
    /// </summary>
    public bool Reads(string table) => Text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
                                       (Text.Contains($"\"{table}\"") || Text.Contains($"[{table}]"));

    public bool InsertsAuditRecords => Text.Contains("INSERT INTO") && Text.Contains("AuditHistory");

    public bool UpdatesAuditHistory => Text.Contains("UPDATE") && Text.Contains("AuditHistory");
}
