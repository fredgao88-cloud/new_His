using System.Security.Cryptography;
using System.Text;
using Dapper;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;

namespace NewHis.SharedKernel.Idempotency;

public sealed record IdempotencyAcquireResult(
    bool IsReplay,
    Guid? LeaseToken,
    int? CachedStatus,
    string? CachedBodyJson);

/// <summary>
/// 遵循 api-contract-v1.md 幂等租约规范：
/// 1. 写接口按 (actor_user_id, idempotency_key) 抢占 PROCESSING；
/// 2. 相同 key 不同请求体返回 409 IDEMPOTENCY_CONFLICT；
/// 3. 租约未过期且 PROCESSING 返回 409 IDEMPOTENCY_IN_PROGRESS；
/// 4. 租约过期接管生成新 lease_token，回写强制带 WHERE lease_token = @mine。
/// </summary>
public sealed class IdempotencyStore(IDbConnectionFactory connectionFactory)
{
    public static string ComputeRequestHash(string payload)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public async Task<IdempotencyAcquireResult> AcquireAsync(
        long actorUserId,
        string idempotencyKey,
        string endpoint,
        string requestHash,
        int leaseSeconds = 60,
        CancellationToken ct = default)
    {
        var leaseToken = Guid.NewGuid();
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);

        const string insertSql = """
            INSERT INTO int_idempotency_key
                (actor_user_id, idempotency_key, endpoint, request_hash, status, locked_until, lease_token, expires_at)
            VALUES
                (@ActorUserId, @Key, @Endpoint, @Hash, 'PROCESSING', NOW() + make_interval(secs => @LeaseSeconds), @LeaseToken, NOW() + INTERVAL '24 hours')
            ON CONFLICT (actor_user_id, idempotency_key) DO NOTHING;
            """;

        var inserted = await conn.ExecuteAsync(new CommandDefinition(insertSql, new
        {
            ActorUserId = actorUserId,
            Key = idempotencyKey,
            Endpoint = endpoint,
            Hash = requestHash,
            LeaseSeconds = leaseSeconds,
            LeaseToken = leaseToken
        }, cancellationToken: ct));

        if (inserted == 1)
        {
            return new IdempotencyAcquireResult(false, leaseToken, null, null);
        }

        const string selectSql = """
            SELECT request_hash AS RequestHash,
                   status AS Status,
                   locked_until AS LockedUntil,
                   response_status AS ResponseStatus,
                   response_body::text AS ResponseBody
            FROM int_idempotency_key
            WHERE actor_user_id = @ActorUserId AND idempotency_key = @Key;
            """;

        var existing = await conn.QuerySingleOrDefaultAsync<IdempotencyRow>(
            new CommandDefinition(selectSql, new { ActorUserId = actorUserId, Key = idempotencyKey }, cancellationToken: ct));

        if (existing is null)
        {
            throw new BusinessException(ErrorCodes.IdempotencyInProgress, "幂等锁状态异常", "请稍后重试。", 409);
        }

        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
        {
            throw new BusinessException(
                ErrorCodes.IdempotencyConflict,
                "幂等键冲突",
                "相同的 Idempotency-Key 被用于不同请求内容，请生成新的幂等键。",
                409);
        }

        if (existing.Status == "COMPLETED")
        {
            return new IdempotencyAcquireResult(true, null, existing.ResponseStatus, existing.ResponseBody);
        }

        if (existing.Status == "PROCESSING" && existing.LockedUntil.HasValue && existing.LockedUntil.Value > DateTimeOffset.UtcNow)
        {
            throw new BusinessException(
                ErrorCodes.IdempotencyInProgress,
                "请求正在处理中",
                "相同的操作正在执行，请勿重复提交。",
                409);
        }

        // 租约过期或上次为 FAILED 时原子接管，生成新 lease_token
        const string takeoverSql = """
            UPDATE int_idempotency_key
            SET status = 'PROCESSING',
                locked_until = NOW() + make_interval(secs => @LeaseSeconds),
                lease_token = @LeaseToken
            WHERE actor_user_id = @ActorUserId
              AND idempotency_key = @Key
              AND (status = 'FAILED' OR (status = 'PROCESSING' AND (locked_until IS NULL OR locked_until <= NOW())));
            """;

        var taken = await conn.ExecuteAsync(new CommandDefinition(takeoverSql, new
        {
            ActorUserId = actorUserId,
            Key = idempotencyKey,
            LeaseSeconds = leaseSeconds,
            LeaseToken = leaseToken
        }, cancellationToken: ct));

        if (taken == 0)
        {
            throw new BusinessException(
                ErrorCodes.IdempotencyInProgress,
                "请求正在处理中",
                "相同的操作正在被其他会话处理，请稍候。",
                409);
        }

        return new IdempotencyAcquireResult(false, leaseToken, null, null);
    }

    public async Task CompleteAsync(long actorUserId, string idempotencyKey, Guid leaseToken, int statusCode, string responseBodyJson, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        const string sql = """
            UPDATE int_idempotency_key
            SET status = 'COMPLETED',
                response_status = @StatusCode,
                response_body = CAST(@Body AS jsonb),
                locked_until = NULL
            WHERE actor_user_id = @ActorUserId
              AND idempotency_key = @Key
              AND lease_token = @LeaseToken;
            """;
        await conn.ExecuteAsync(new CommandDefinition(sql, new
        {
            ActorUserId = actorUserId,
            Key = idempotencyKey,
            LeaseToken = leaseToken,
            StatusCode = statusCode,
            Body = responseBodyJson
        }, cancellationToken: ct));
    }

    public async Task FailAsync(long actorUserId, string idempotencyKey, Guid leaseToken, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        const string sql = """
            UPDATE int_idempotency_key
            SET status = 'FAILED',
                locked_until = NULL
            WHERE actor_user_id = @ActorUserId
              AND idempotency_key = @Key
              AND lease_token = @LeaseToken;
            """;
        await conn.ExecuteAsync(new CommandDefinition(sql, new
        {
            ActorUserId = actorUserId,
            Key = idempotencyKey,
            LeaseToken = leaseToken
        }, cancellationToken: ct));
    }

    private sealed class IdempotencyRow
    {
        public string RequestHash { get; init; } = "";
        public string Status { get; init; } = "";
        public DateTimeOffset? LockedUntil { get; init; }
        public int? ResponseStatus { get; init; }
        public string? ResponseBody { get; init; }
    }
}
