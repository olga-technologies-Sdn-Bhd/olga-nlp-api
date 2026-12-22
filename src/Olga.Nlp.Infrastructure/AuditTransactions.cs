using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using Olga.Nlp.Application;

namespace Olga.Nlp.Infrastructure;

public static class AuditTransactions
{
    public static ValueTask<NpgsqlTransaction> BeginAuditedTransactionAsync(this NpgsqlConnection connection, CancellationToken ct = default) =>
        connection.BeginAuditedTransactionAsync(IsolationLevel.ReadCommitted, ct);

    public static async ValueTask<NpgsqlTransaction> BeginAuditedTransactionAsync(this NpgsqlConnection connection, IsolationLevel isolation, CancellationToken ct = default)
    {
        var transaction = await connection.BeginTransactionAsync(isolation, ct);
        try { await SetActorAsync(connection, transaction, ct); return transaction; }
        catch { await transaction.DisposeAsync(); throw; }
    }

    // For an isolated write on an already-owned connection. Explicit transactions are preserved.
    public static async Task<int> ExecuteAuditedNonQueryAsync(this NpgsqlCommand command, CancellationToken ct = default)
    {
        if (command.Transaction is not null) return await command.ExecuteNonQueryAsync(ct);
        var connection = command.Connection ?? throw new InvalidOperationException("An audited write requires an owned connection.");
        var close = connection.State != ConnectionState.Open;
        if (close) await connection.OpenAsync(ct);
        try
        {
            await using var transaction = await connection.BeginAuditedTransactionAsync(ct);
            command.Transaction = transaction;
            try
            {
                var count = await command.ExecuteNonQueryAsync(ct);
                await transaction.CommitAsync(ct);
                return count;
            }
            finally { command.Transaction = null; }
        }
        finally { if (close) await connection.CloseAsync(); }
    }

    internal static async Task SetActorAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        if (CurrentActor.Id is null) return;
        await using var command = Command(connection, transaction);
        await command.ExecuteNonQueryAsync(ct);
    }
    internal static void SetActor(DbConnection connection, DbTransaction transaction)
    {
        if (CurrentActor.Id is null) return;
        using var command = Command(connection, transaction);
        command.ExecuteNonQuery();
    }
    private static DbCommand Command(DbConnection connection, DbTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT ops.set_audit_context(@audit_actor)";
        var actor = command.CreateParameter(); actor.ParameterName = "audit_actor"; actor.Value = CurrentActor.Id;
        command.Parameters.Add(actor);
        return command;
    }
}

public sealed class AuditTransactionInterceptor : DbTransactionInterceptor
{
    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    { AuditTransactions.SetActor(connection, result); return result; }
    public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    { await AuditTransactions.SetActorAsync(connection, result, cancellationToken); return result; }
}

