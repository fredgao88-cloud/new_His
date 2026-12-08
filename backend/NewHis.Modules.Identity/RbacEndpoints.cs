using System.Security.Claims;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;
using NewHis.SharedKernel.Security;

namespace NewHis.Modules.Identity;

public sealed record CreateUserRequest(
    string Username,
    string Password,
    long? StaffId,
    IReadOnlyList<long> RoleIds);

public sealed record UpdateUserRequest(
    long? StaffId,
    bool IsActive,
    bool IsLocked,
    IReadOnlyList<long> RoleIds);

public sealed record ResetPasswordRequest(string NewPassword);

public sealed record UpsertRoleRequest(
    string Code,
    string Name,
    IReadOnlyList<string> Permissions);

public static class RbacEndpoints
{
    public static readonly IReadOnlyList<object> PermissionCatalog =
    [
        new { code = "op:register", name = "门诊挂号与退号", group = "门诊业务" },
        new { code = "op:consult", name = "门诊医生接诊", group = "门诊业务" },
        new { code = "op:rx", name = "门诊处方与检查开立", group = "门诊业务" },
        new { code = "op:admit_notice", name = "开立入院通知单（住院证）", group = "门诊业务" },
        new { code = "op:settle", name = "门诊收费结算", group = "收费与药房" },
        new { code = "op:refund", name = "门诊退费与日结", group = "收费与药房" },
        new { code = "pharmacy:dispense", name = "药房发药确认", group = "收费与药房" },
        new { code = "pharmacy:return", name = "药房退药入库", group = "收费与药房" },
        new { code = "inventory:read", name = "药房库存查看", group = "收费与药房" },
        new { code = "ip:admit", name = "住院入院登记", group = "住院业务" },
        new { code = "ip:deposit", name = "住院预交金缴退", group = "住院业务" },
        new { code = "ip:enter_ward", name = "护士站入区分床", group = "住院业务" },
        new { code = "ip:transfer_bed", name = "患者换床/转科", group = "住院业务" },
        new { code = "ip:order", name = "住院医生开立/停嘱", group = "住院业务" },
        new { code = "ip:order_verify", name = "护士站医嘱审核", group = "住院业务" },
        new { code = "ip:order_execute", name = "护士站医嘱执行计费", group = "住院业务" },
        new { code = "ip:discharge_settle", name = "住院出院结算", group = "住院业务" },
        new { code = "emr:write", name = "病历文书书写与暂存", group = "病历与报告" },
        new { code = "emr:sign", name = "病历文书签名锁定", group = "病历与报告" },
        new { code = "ip:vitals", name = "体温单/三测单录入", group = "病历与报告" },
        new { code = "lis:read", name = "检验与内镜报告调阅", group = "病历与报告" },
        new { code = "yb:reconcile", name = "医保读卡/签到/对账/4101A", group = "医保与平台" },
        new { code = "dict:manage", name = "基础字典与系统参数维护", group = "医保与平台" },
        new { code = "rbac:manage", name = "用户、角色与权限管理", group = "医保与平台" },
        new { code = "*", name = "全系统超级管理员权限", group = "医保与平台" },
    ];

    public static RouteGroupBuilder MapRbacEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/rbac").WithTags("RBAC & Security Audit").RequireAuthorization();

        // 1. 权限点清单
        group.MapGet("/permissions", () => Results.Ok(PermissionCatalog))
            .RequireAnyPermission("rbac:manage");

        // 2. 角色列表
        group.MapGet("/roles", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = (await conn.QueryAsync<RoleRow>(new CommandDefinition("""
                SELECT r.id AS Id, r.code AS Code, r.name AS Name,
                       r.permissions::text AS PermissionsJson,
                       (SELECT COUNT(*)::int FROM sys_user_role ur WHERE ur.role_id = r.id) AS UserCount
                FROM sys_role r
                ORDER BY r.id;
                """, cancellationToken: ct))).ToList();

            return Results.Ok(rows.Select(r => new
            {
                r.Id,
                r.Code,
                r.Name,
                permissions = JsonSerializer.Deserialize<List<string>>(r.PermissionsJson) ?? new List<string>(),
                r.UserCount
            }));
        }).RequireAnyPermission("rbac:manage");

        // 3. 新建角色
        group.MapPost("/roles", async (
            UpsertRoleRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.Name))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "角色编码和名称不能为空。", 400);
            }

            var permsJson = JsonSerializer.Serialize(req.Permissions.Distinct().ToList());
            var id = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var newId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO sys_role (code, name, permissions)
                    VALUES (@Code, @Name, CAST(@Perms AS jsonb))
                    RETURNING id;
                    """, new { Code = req.Code.Trim().ToUpperInvariant(), Name = req.Name.Trim(), Perms = permsJson }, tx, cancellationToken: ct));

                await WriteAuditAsync(conn, tx, http, principal, "ROLE_CREATE", "sys_role", newId.ToString(), null, req, ct);
                return newId;
            }, ct);

            return Results.Created($"/api/v1/rbac/roles/{id}", new { id });
        }).RequireAnyPermission("rbac:manage");

        // 4. 更新角色与权限点
        group.MapPut("/roles/{id:long}", async (
            long id,
            UpsertRoleRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var permsJson = JsonSerializer.Serialize(req.Permissions.Distinct().ToList());
            await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var before = await conn.QuerySingleOrDefaultAsync<string>(
                    new CommandDefinition("SELECT permissions::text FROM sys_role WHERE id = @Id FOR UPDATE;", new { Id = id }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "角色不存在", $"未找到角色 ID={id}。", 404);

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE sys_role SET name = @Name, permissions = CAST(@Perms AS jsonb)
                    WHERE id = @Id;
                    """, new { Id = id, Name = req.Name.Trim(), Perms = permsJson }, tx, cancellationToken: ct));

                await WriteAuditAsync(conn, tx, http, principal, "ROLE_UPDATE", "sys_role", id.ToString(), new { permissions = before }, req, ct);
                return 0;
            }, ct);

            return Results.Ok(new { id });
        }).RequireAnyPermission("rbac:manage");

        // 5. 用户账号列表
        group.MapGet("/users", async (string? q, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            var kw = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var users = (await conn.QueryAsync<UserListRow>(new CommandDefinition("""
                SELECT u.id AS Id, u.username AS Username, u.staff_id AS StaffId,
                       COALESCE(s.staff_no, '') AS StaffNo, COALESCE(s.name, u.username) AS DisplayName,
                       s.staff_type AS StaffType, d.name AS DeptName,
                       u.is_active AS IsActive, u.is_locked AS IsLocked,
                       u.last_login_at AS LastLoginAt, u.created_at AS CreatedAt
                FROM sys_user u
                LEFT JOIN sys_staff s ON s.id = u.staff_id
                LEFT JOIN sys_dept d ON d.id = s.dept_id
                WHERE (@Kw IS NULL OR u.username ILIKE '%' || @Kw || '%' OR s.name ILIKE '%' || @Kw || '%' OR s.staff_no ILIKE '%' || @Kw || '%')
                ORDER BY u.id;
                """, new { Kw = kw }, cancellationToken: ct))).ToList();

            var userRoles = (await conn.QueryAsync<(long UserId, long RoleId, string RoleCode, string RoleName)>(new CommandDefinition("""
                SELECT ur.user_id, r.id, r.code, r.name
                FROM sys_user_role ur
                INNER JOIN sys_role r ON r.id = ur.role_id;
                """, cancellationToken: ct))).GroupBy(x => x.UserId).ToDictionary(g => g.Key, g => g.ToList());

            return Results.Ok(users.Select(u =>
            {
                var roles = userRoles.GetValueOrDefault(u.Id) ?? new();
                return new
                {
                    u.Id, u.Username, u.StaffId, u.StaffNo, u.DisplayName, u.StaffType, u.DeptName,
                    u.IsActive, u.IsLocked, u.LastLoginAt, u.CreatedAt,
                    roleIds = roles.Select(r => r.RoleId).ToList(),
                    roles = roles.Select(r => new { id = r.RoleId, code = r.RoleCode, name = r.RoleName }).ToList()
                };
            }));
        }).RequireAnyPermission("rbac:manage");

        // 6. 新建用户账号
        group.MapPost("/users", async (
            CreateUserRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password) || req.Password.Length < 6)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "用户名不能为空且密码长度至少 6 位。", 400);
            }

            var id = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var exists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT EXISTS(SELECT 1 FROM sys_user WHERE username = @U);", new { U = req.Username.Trim() }, tx, cancellationToken: ct));
                if (exists)
                {
                    throw new BusinessException(ErrorCodes.ValidationFailed, "账号已存在", $"用户名 {req.Username} 已被占用。", 409);
                }

                var hash = PasswordHasher.Hash(req.Password);
                var userId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO sys_user (username, password_hash, staff_id, is_active, is_locked)
                    VALUES (@Username, @Hash, @StaffId, TRUE, FALSE)
                    RETURNING id;
                    """, new { Username = req.Username.Trim(), Hash = hash, req.StaffId }, tx, cancellationToken: ct));

                foreach (var roleId in req.RoleIds.Distinct())
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "INSERT INTO sys_user_role (user_id, role_id) VALUES (@UserId, @RoleId) ON CONFLICT DO NOTHING;",
                        new { UserId = userId, RoleId = roleId }, tx, cancellationToken: ct));
                }

                await WriteAuditAsync(conn, tx, http, principal, "USER_CREATE", "sys_user", userId.ToString(), null,
                    new { req.Username, req.StaffId, req.RoleIds }, ct);
                return userId;
            }, ct);

            return Results.Created($"/api/v1/rbac/users/{id}", new { id, username = req.Username.Trim() });
        }).RequireAnyPermission("rbac:manage");

        // 7. 更新用户状态与角色
        group.MapPut("/users/{id:long}", async (
            long id,
            UpdateUserRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var updated = await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE sys_user
                    SET staff_id = @StaffId, is_active = @IsActive, is_locked = @IsLocked
                    WHERE id = @Id;
                    """, new { Id = id, req.StaffId, req.IsActive, req.IsLocked }, tx, cancellationToken: ct));

                if (updated == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "用户不存在", $"未找到用户 ID={id}。", 404);
                }

                await conn.ExecuteAsync(new CommandDefinition("DELETE FROM sys_user_role WHERE user_id = @Id;", new { Id = id }, tx, cancellationToken: ct));
                foreach (var roleId in req.RoleIds.Distinct())
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "INSERT INTO sys_user_role (user_id, role_id) VALUES (@UserId, @RoleId) ON CONFLICT DO NOTHING;",
                        new { UserId = id, RoleId = roleId }, tx, cancellationToken: ct));
                }

                await WriteAuditAsync(conn, tx, http, principal, "USER_UPDATE", "sys_user", id.ToString(), null, req, ct);
                return 0;
            }, ct);

            return Results.Ok(new { id });
        }).RequireAnyPermission("rbac:manage");

        // 8. 重置密码
        group.MapPost("/users/{id:long}/reset-password", async (
            long id,
            ResetPasswordRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.NewPassword) || req.NewPassword.Length < 6)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "密码不合规", "新密码长度至少 6 位。", 400);
            }

            await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var hash = PasswordHasher.Hash(req.NewPassword);
                var updated = await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE sys_user SET password_hash = @Hash, is_locked = FALSE WHERE id = @Id;",
                    new { Id = id, Hash = hash }, tx, cancellationToken: ct));
                if (updated == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "用户不存在", $"未找到用户 ID={id}。", 404);
                }
                await WriteAuditAsync(conn, tx, http, principal, "USER_RESET_PASSWORD", "sys_user", id.ToString(), null, new { reset = true }, ct);
                return 0;
            }, ct);

            return Results.Ok(new { id, reset = true });
        }).RequireAnyPermission("rbac:manage");

        // 9. 安全与权限审计日志查询
        group.MapGet("/audit-logs", async (string? action, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT id, trace_id AS "traceId", actor_user_id AS "actorUserId",
                       actor_name AS "actorName", action, resource_type AS "resourceType",
                       resource_id AS "resourceId", after_json::text AS "afterJson",
                       client_ip AS "clientIp", created_at AS "createdAt"
                FROM sys_audit_log
                WHERE (@Action IS NULL OR action = @Action)
                ORDER BY id DESC
                LIMIT 100;
                """, new { Action = string.IsNullOrWhiteSpace(action) ? null : action.Trim() }, cancellationToken: ct));
            return Results.Ok(rows);
        }).RequireAnyPermission("rbac:manage");

        return api;
    }

    private static async Task WriteAuditAsync(
        Npgsql.NpgsqlConnection conn,
        Npgsql.NpgsqlTransaction tx,
        HttpContext http,
        ClaimsPrincipal principal,
        string action,
        string resourceType,
        string resourceId,
        object? beforeObj,
        object? afterObj,
        CancellationToken ct)
    {
        var traceId = http.Items["TraceId"]?.ToString() ?? http.TraceIdentifier;
        long.TryParse(principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId);
        var actorName = principal.FindFirstValue("display_name") ?? principal.Identity?.Name ?? "unknown";
        var ip = http.Connection.RemoteIpAddress?.ToString();

        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO sys_audit_log (trace_id, actor_user_id, actor_name, action, resource_type, resource_id, before_json, after_json, client_ip)
            VALUES (@TraceId, @ActorId, @ActorName, @Action, @ResType, @ResId, CAST(@Before AS jsonb), CAST(@After AS jsonb), @Ip);
            """, new
        {
            TraceId = traceId,
            ActorId = actorId > 0 ? actorId : (long?)null,
            ActorName = actorName,
            Action = action,
            ResType = resourceType,
            ResId = resourceId,
            Before = beforeObj is null ? null : JsonSerializer.Serialize(beforeObj),
            After = afterObj is null ? null : JsonSerializer.Serialize(afterObj),
            Ip = ip
        }, tx, cancellationToken: ct));
    }

    private sealed class RoleRow
    {
        public long Id { get; init; }
        public string Code { get; init; } = "";
        public string Name { get; init; } = "";
        public string PermissionsJson { get; init; } = "[]";
        public int UserCount { get; init; }
    }

    private sealed class UserListRow
    {
        public long Id { get; init; }
        public string Username { get; init; } = "";
        public long? StaffId { get; init; }
        public string StaffNo { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string? StaffType { get; init; }
        public string? DeptName { get; init; }
        public bool IsActive { get; init; }
        public bool IsLocked { get; init; }
        public DateTimeOffset? LastLoginAt { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
    }
}
