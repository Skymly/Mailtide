using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mailtide.Core.Tests;

/// <summary>Explains actual EF commands with their bound parameters on the fixture connection.</summary>
internal sealed class SqliteQueryPlans : DbCommandInterceptor, IObserver<DiagnosticListener>,
    IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly string _database;
    private readonly IDisposable? _listeners;
    private IDisposable? _commands;
    public int MaxParameters { get; private set; }
    public Dictionary<string, string[]> Plans { get; } = [];

    public SqliteQueryPlans(string database, bool listen = true)
    {
        _database = database;
        if (listen)
        {
            _listeners = DiagnosticListener.AllListeners.Subscribe(this);
        }
    }

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "Microsoft.EntityFrameworkCore")
        {
            _commands = listener.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name);
        }
    }

    public void OnNext(KeyValuePair<string, object?> item)
    {
        if (item.Value is CommandEventData { Command: SqliteCommand command })
        {
            Explain(command);
        }
    }

    // EF can initialize a non-query before opening its connection. Explain
    // on execution, once the real connection and transaction are available.
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Explain((SqliteCommand)command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(ReaderExecuting(command, eventData, result));

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Explain((SqliteCommand)command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(NonQueryExecuting(command, eventData, result));

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Explain((SqliteCommand)command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(ScalarExecuting(command, eventData, result));

    private void Explain(SqliteCommand original)
    {
        if (original.Connection?.DataSource != _database)
        {
            return;
        }

        MaxParameters = Math.Max(MaxParameters, original.Parameters.Count);
        var sql = original.CommandText.Trim().TrimEnd(';');
        // EXPLAIN applies to one statement only. Never replay a trailing mutation.
        if (sql.Contains(';') || Plans.ContainsKey(sql))
        {
            return;
        }

        using var command = original.Connection.CreateCommand();
        command.Transaction = original.Transaction;
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (SqliteParameter parameter in original.Parameters)
        {
            command.Parameters.AddWithValue(parameter.ParameterName, parameter.Value);
        }

        using var reader = command.ExecuteReader();
        var details = new List<string>();
        while (reader.Read())
        {
            details.Add(reader.GetString(3));
        }

        Plans.Add(sql, details.ToArray());
    }

    public void OnCompleted() { }

    public void OnError(Exception error) => throw error;

    public void Dispose()
    {
        _commands?.Dispose();
        _listeners?.Dispose();
    }
}
