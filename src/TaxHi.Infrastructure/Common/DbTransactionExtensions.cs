using System.Data;
using System.Data.Common;

namespace TaxHi.Infrastructure.Common;

/// <summary>
/// Runs repository writes inside an explicit client-side transaction (BEGIN TRANSACTION / COMMIT / ROLLBACK).
/// <para>
/// Every command executed by <c>operation</c> must be given the supplied transaction; on success the transaction is
/// committed, on any exception (SQL error, timeout, cancellation, mapping failure) it is rolled back and the original
/// exception is rethrown unchanged, so callers keep seeing exactly the errors they see today.
/// </para>
/// <para>
/// The connection is opened only when it is closed, and closed again afterwards only if it was opened here — the same
/// rule Dapper applies on its own, so the scoped connection is left in the state it was found.
/// </para>
/// <para>
/// Only use this for procedures that are safe to call inside a caller's transaction: those with no transaction of
/// their own, those that only start one when <c>@@TRANCOUNT = 0</c>, or those whose own BEGIN/COMMIT is unconditional
/// and which roll back only on the way to THROW. A procedure that runs ROLLBACK and then still returns a result
/// (a "soft" failure) would raise error 266 inside an outer transaction and must not be wrapped.
/// </para>
/// </summary>
internal static class DbTransactionExtensions
{
    public static async Task ExecuteInTransactionAsync(
        this IDbConnection connection,
        Func<IDbTransaction, Task> operation,
        CancellationToken cancellationToken = default)
    {
        await connection.ExecuteInTransactionAsync<object?>(
            async transaction =>
            {
                await operation(transaction);
                return null;
            },
            cancellationToken);
    }

    public static async Task<T> ExecuteInTransactionAsync<T>(
        this IDbConnection connection,
        Func<IDbTransaction, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(operation);

        var openedHere = false;
        if (connection.State == ConnectionState.Closed)
        {
            if (connection is DbConnection dbConnection)
                await dbConnection.OpenAsync(cancellationToken);
            else
                connection.Open();
            openedHere = true;
        }

        try
        {
            // Read committed is SQL Server's default, so the procedures run under the same isolation as before
            // and nothing different is left on the pooled connection.
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            try
            {
                var result = await operation(transaction);

                // The work has completed; commit regardless of a late cancellation, as the procedure's own
                // COMMIT would have done before this change.
                if (transaction is DbTransaction dbTransaction)
                    await dbTransaction.CommitAsync(CancellationToken.None);
                else
                    transaction.Commit();

                return result;
            }
            catch
            {
                TryRollback(transaction);
                throw;
            }
        }
        finally
        {
            if (openedHere)
                connection.Close();
        }
    }

    /// <summary>
    /// Rolls back without ever masking the original exception. SQL Server may already have rolled the transaction
    /// back itself (XACT_ABORT, deadlock victim, a procedure's CATCH block); the client transaction is then
    /// "zombied" and a further rollback would throw, so that case is skipped or swallowed.
    /// </summary>
    private static void TryRollback(IDbTransaction transaction)
    {
        try
        {
            if (transaction.Connection is not null)
                transaction.Rollback();
        }
        catch (Exception)
        {
            // Nothing left to undo, or the connection is broken (the server discards the transaction with it).
        }
    }
}
