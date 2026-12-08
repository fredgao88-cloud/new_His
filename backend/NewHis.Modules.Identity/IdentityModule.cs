using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;
using NewHis.SharedKernel.Security;

namespace NewHis.Modules.Identity;

public sealed record LoginRequest(string Username, string Password);

public sealed record LoginResponse(
    string AccessToken,
    int ExpiresInSeconds,
    UserProfileDto User);

public sealed record UserProfileDto(
    long UserId,
    long? StaffId,
    string Username,
    string StaffNo,
    string DisplayName,
    string StaffType,
    long? DeptId,
    string? DeptName,
    long? WardId,
    string? WardName,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions);

public static class IdentityModule
{
    public static IServiceCollection AddIdentityModule(this IServiceCollection services)
    {
        return services;
    }

    public static RouteGroupBuilder MapIdentityEndpoints(this RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth").WithTags("Identity & Auth");

        auth.MapPost("/login", async (
            LoginRequest req,
            IDbConnectionFactory dbFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "用户名和密码不能为空。", 400);
            }

            await using var conn = await dbFactory.OpenConnectionAsync(ct);

            const string sql = """
                SELECT u.id AS UserId,
                       u.username AS Username,
                       u.password_hash AS PasswordHash,
                       u.is_locked AS IsLocked,
                       u.is_active AS IsActive,
                       s.id AS StaffId,
                       COALESCE(s.staff_no, '') AS StaffNo,
                       COALESCE(s.name, u.username) AS DisplayName,
                       COALESCE(s.staff_type, 'ADMIN') AS StaffType,
                       s.dept_id AS DeptId,
                       d.name AS DeptName,
                       s.ward_id AS WardId,
                       w.name AS WardName
                FROM sys_user u
                LEFT JOIN sys_staff s ON s.id = u.staff_id
                LEFT JOIN sys_dept d ON d.id = s.dept_id
                LEFT JOIN sys_ward w ON w.id = s.ward_id
                WHERE u.username = @Username;
                """;

            var user = await conn.QuerySingleOrDefaultAsync<UserAuthRow>(
                new CommandDefinition(sql, new { Username = req.Username.Trim() }, cancellationToken: ct));

            if (user is null || !user.IsActive || user.IsLocked || !PasswordHasher.Verify(req.Password, user.PasswordHash))
            {
                throw new BusinessException(ErrorCodes.Unauthorized, "认证失败", "用户名或密码错误，或账号已被停用/锁定。", 401);
            }

            var roleRows = (await conn.QueryAsync<(string Code, string PermsJson)>(
                new CommandDefinition("""
                    SELECT r.code, r.permissions::text
                    FROM sys_user_role ur
                    INNER JOIN sys_role r ON r.id = ur.role_id
                    WHERE ur.user_id = @UserId;
                    """, new { user.UserId }, cancellationToken: ct))).ToList();

            var roles = roleRows.Select(r => r.Code).Distinct().ToList();
            var permissions = roleRows
                .SelectMany(r => JsonSerializer.Deserialize<List<string>>(r.PermsJson) ?? new List<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE sys_user SET last_login_at = NOW() WHERE id = @UserId;",
                new { user.UserId }, cancellationToken: ct));

            var jwtKey = config["Jwt:SecretKey"] ?? "NewHis-Dev-Only-Jwt-Secret-Key-Change-In-Prod-2026!";
            var issuer = config["Jwt:Issuer"] ?? "NewHis";
            var audience = config["Jwt:Audience"] ?? "NewHis.Web";
            var expiresSeconds = int.TryParse(config["Jwt:ExpiresSeconds"], out var sec) ? sec : 28800;

            var claims = new List<Claim>
            {
                new(JwtRegisteredClaimNames.Sub, user.UserId.ToString()),
                new(JwtRegisteredClaimNames.UniqueName, user.Username),
                new("display_name", user.DisplayName),
                new("staff_no", user.StaffNo),
                new("staff_type", user.StaffType),
            };
            if (user.StaffId.HasValue) claims.Add(new("staff_id", user.StaffId.Value.ToString()));
            if (user.DeptId.HasValue) claims.Add(new("dept_id", user.DeptId.Value.ToString()));
            if (user.WardId.HasValue) claims.Add(new("ward_id", user.WardId.Value.ToString()));
            foreach (var role in roles) claims.Add(new(ClaimTypes.Role, role));
            foreach (var perm in permissions) claims.Add(new("perm", perm));

            var creds = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
                SecurityAlgorithms.HmacSha256);

            var token = new JwtSecurityToken(
                issuer: issuer,
                audience: audience,
                claims: claims,
                expires: DateTime.UtcNow.AddSeconds(expiresSeconds),
                signingCredentials: creds);

            var tokenString = new JwtSecurityTokenHandler().WriteToken(token);
            var profile = new UserProfileDto(
                user.UserId, user.StaffId, user.Username, user.StaffNo,
                user.DisplayName, user.StaffType, user.DeptId, user.DeptName,
                user.WardId, user.WardName, roles, permissions);

            return Results.Ok(new LoginResponse(tokenString, expiresSeconds, profile));
        }).AllowAnonymous();

        auth.MapGet("/me", async (ClaimsPrincipal principal, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            var sub = principal.FindFirstValue(JwtRegisteredClaimNames.Sub)
                      ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!long.TryParse(sub, out var userId))
            {
                throw new BusinessException(ErrorCodes.Unauthorized, "未登录", "请先登录系统。", 401);
            }

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            const string sql = """
                SELECT u.id AS UserId,
                       u.username AS Username,
                       s.id AS StaffId,
                       COALESCE(s.staff_no, '') AS StaffNo,
                       COALESCE(s.name, u.username) AS DisplayName,
                       COALESCE(s.staff_type, 'ADMIN') AS StaffType,
                       s.dept_id AS DeptId,
                       d.name AS DeptName,
                       s.ward_id AS WardId,
                       w.name AS WardName
                FROM sys_user u
                LEFT JOIN sys_staff s ON s.id = u.staff_id
                LEFT JOIN sys_dept d ON d.id = s.dept_id
                LEFT JOIN sys_ward w ON w.id = s.ward_id
                WHERE u.id = @UserId;
                """;
            var user = await conn.QuerySingleOrDefaultAsync<UserAuthRow>(
                new CommandDefinition(sql, new { UserId = userId }, cancellationToken: ct))
                ?? throw new BusinessException(ErrorCodes.Unauthorized, "账号不存在", "当前会话关联用户不存在。", 401);

            var roleRows = (await conn.QueryAsync<(string Code, string PermsJson)>(
                new CommandDefinition("""
                    SELECT r.code, r.permissions::text FROM sys_user_role ur
                    INNER JOIN sys_role r ON r.id = ur.role_id
                    WHERE ur.user_id = @UserId;
                    """, new { UserId = userId }, cancellationToken: ct))).ToList();

            var roles = roleRows.Select(r => r.Code).Distinct().ToList();
            var permissions = roleRows
                .SelectMany(r => JsonSerializer.Deserialize<List<string>>(r.PermsJson) ?? new List<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Results.Ok(new UserProfileDto(
                user.UserId, user.StaffId, user.Username, user.StaffNo,
                user.DisplayName, user.StaffType, user.DeptId, user.DeptName,
                user.WardId, user.WardName, roles, permissions));
        }).RequireAuthorization();

        var sys = api.MapGroup("/sys").WithTags("Organization & System").RequireAuthorization();

        sys.MapGet("/departments", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition(
                "SELECT id, code, name, dept_type AS \"deptType\", pinyin_code AS \"pinyinCode\", is_active AS \"isActive\" FROM sys_dept WHERE is_active = TRUE ORDER BY code;",
                cancellationToken: ct));
            return Results.Ok(rows);
        });

        sys.MapGet("/wards", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT w.id, w.code, w.name, w.dept_id AS "deptId", d.name AS "deptName",
                       COUNT(b.id) AS "totalBeds",
                       COUNT(b.id) FILTER (WHERE b.bed_status = 'VACANT') AS "vacantBeds"
                FROM sys_ward w
                LEFT JOIN sys_dept d ON d.id = w.dept_id
                LEFT JOIN sys_bed b ON b.ward_id = w.id AND b.is_active = TRUE
                WHERE w.is_active = TRUE
                GROUP BY w.id, d.name
                ORDER BY w.code;
                """, cancellationToken: ct));
            return Results.Ok(rows);
        });

        sys.MapGet("/configs", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition(
                "SELECT config_key AS \"configKey\", config_value AS \"configValue\", description FROM sys_config ORDER BY config_key;",
                cancellationToken: ct));
            return Results.Ok(rows);
        });

        api.MapDictionaryEndpoints();
        api.MapRbacEndpoints();

        return api;
    }

    private sealed class UserAuthRow
    {
        public long UserId { get; init; }
        public string Username { get; init; } = "";
        public string PasswordHash { get; init; } = "";
        public bool IsLocked { get; init; }
        public bool IsActive { get; init; }
        public long? StaffId { get; init; }
        public string StaffNo { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string StaffType { get; init; } = "";
        public long? DeptId { get; init; }
        public string? DeptName { get; init; }
        public long? WardId { get; init; }
        public string? WardName { get; init; }
    }
}
