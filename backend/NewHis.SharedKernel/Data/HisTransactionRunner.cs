using System.Data;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace NewHis.SharedKernel.Data;

public interface IDbConnectionFactory
{
    Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct = default);
}

public sealed class NpgsqlConnectionFactory(string connectionString) : IDbConnectionFactory
{
    public async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }
}

/// <summary>
/// 遵循主文档第 9.7 节铁律：
/// 1. 统一设置 SET LOCAL lock_timeout = '3s'；
/// 2. 患者级根锁（住院锁 ip_admission，门诊锁 op_registration）；
/// 3. 本地事务阶段遇 40P01（死锁）或 55P03（锁超时）自动整事务重试最多 2 次；
/// 4. EF Core 与 Dapper 复用同一连接与事务。
/// </summary>
public static class HisTransactionRunner
{
    private const int MaxRetries = 2;

    public static async Task<T> ExecuteAsync<T>(
        IDbConnectionFactory factory,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> action,
        CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var conn = await factory.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            try
            {
                await conn.ExecuteAsync(new CommandDefinition("SET LOCAL lock_timeout = '3s';", transaction: tx, cancellationToken: ct));
                var result = await action(conn, tx);
                await tx.CommitAsync(ct);
                return result;
            }
            catch (PostgresException ex) when (attempt < MaxRetries && (ex.SqlState == PostgresErrorCodes.DeadlockDetected || ex.SqlState == PostgresErrorCodes.LockNotAvailable))
            {
                await tx.RollbackAsync(ct);
                await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), ct);
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }
        }
    }

    public static async Task LockInpatientAdmissionAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long admissionId, CancellationToken ct = default)
    {
        await conn.ExecuteScalarAsync<long?>(
            new CommandDefinition("SELECT id FROM ip_admission WHERE id = @Id FOR UPDATE;", new { Id = admissionId }, tx, cancellationToken: ct));
    }

    public static async Task LockOutpatientRegistrationAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long registrationId, CancellationToken ct = default)
    {
        await conn.ExecuteScalarAsync<long?>(
            new CommandDefinition("SELECT id FROM op_registration WHERE id = @Id FOR UPDATE;", new { Id = registrationId }, tx, cancellationToken: ct));
    }

    public static (IDbConnection Connection, IDbTransaction Transaction) GetAmbientDapperContext(DbContext dbContext)
    {
        var currentTx = dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException("EF Core DbContext must have an active transaction before sharing connection with Dapper.");
        return (dbContext.Database.GetDbConnection(), currentTx.GetDbTransaction());
    }
}
