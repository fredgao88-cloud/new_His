using Dapper;
using NewHis.SharedKernel.Security;
using Npgsql;

var connStr = Environment.GetEnvironmentVariable("NEWHIS_DB_CONNECTION")
    ?? (args.Length > 0 ? args[0] : "Host=127.0.0.1;Port=5432;Database=newhis;Username=postgres;Password=postgres");

Console.WriteLine("[NewHis.Migrations] Connecting to PostgreSQL...");
await using var conn = new NpgsqlConnection(connStr);
await conn.OpenAsync();

await conn.ExecuteAsync("""
    CREATE TABLE IF NOT EXISTS schema_migrations (
        version VARCHAR(128) PRIMARY KEY,
        applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
    );
    """);

var sqlDir = Path.Combine(AppContext.BaseDirectory, "Sql");
var files = Directory.GetFiles(sqlDir, "*.sql").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToList();

foreach (var file in files)
{
    var version = Path.GetFileName(file);
    var alreadyApplied = await conn.ExecuteScalarAsync<bool>(
        "SELECT EXISTS(SELECT 1 FROM schema_migrations WHERE version = @Version);",
        new { Version = version });

    if (alreadyApplied)
    {
        Console.WriteLine($"[NewHis.Migrations] Skipping already applied: {version}");
        continue;
    }

    Console.WriteLine($"[NewHis.Migrations] Applying {version}...");
    var sql = await File.ReadAllTextAsync(file);

    await using var tx = await conn.BeginTransactionAsync();
    try
    {
        await conn.ExecuteAsync(sql, transaction: tx);
        await conn.ExecuteAsync(
            "INSERT INTO schema_migrations (version) VALUES (@Version);",
            new { Version = version },
            transaction: tx);
        await tx.CommitAsync();
        Console.WriteLine($"[NewHis.Migrations] Applied {version} successfully.");
    }
    catch
    {
        await tx.RollbackAsync();
        throw;
    }
}

// 初始化开发环境默认登录账号（密码统一为 NewHis@2026，使用 PBKDF2 哈希，幂等插入）
var devUsers = new (string Username, string StaffNo, string RoleCode)[]
{
    ("admin", "0001", "ROLE_ADMIN"),
    ("doc01", "1001", "ROLE_DOCTOR"),
    ("doc02", "1002", "ROLE_DOCTOR"),
    ("nurse01", "2001", "ROLE_NURSE"),
    ("cashier01", "3001", "ROLE_CASHIER"),
    ("pharm01", "4001", "ROLE_PHARMACY"),
};

foreach (var (username, staffNo, roleCode) in devUsers)
{
    var exists = await conn.ExecuteScalarAsync<bool>(
        "SELECT EXISTS(SELECT 1 FROM sys_user WHERE username = @Username);",
        new { Username = username });
    if (exists) continue;

    var staffId = await conn.ExecuteScalarAsync<long?>(
        "SELECT id FROM sys_staff WHERE staff_no = @StaffNo;",
        new { StaffNo = staffNo });
    var roleId = await conn.ExecuteScalarAsync<long?>(
        "SELECT id FROM sys_role WHERE code = @RoleCode;",
        new { RoleCode = roleCode });

    if (staffId is null || roleId is null) continue;

    var passwordHash = PasswordHasher.Hash("NewHis@2026");
    var userId = await conn.ExecuteScalarAsync<long>(
        """
        INSERT INTO sys_user (username, password_hash, staff_id)
        VALUES (@Username, @PasswordHash, @StaffId)
        RETURNING id;
        """,
        new { Username = username, PasswordHash = passwordHash, StaffId = staffId });

    await conn.ExecuteAsync(
        "INSERT INTO sys_user_role (user_id, role_id) VALUES (@UserId, @RoleId) ON CONFLICT DO NOTHING;",
        new { UserId = userId, RoleId = roleId });
    Console.WriteLine($"[NewHis.Migrations] Seeded dev user: {username} ({roleCode})");
}

Console.WriteLine("[NewHis.Migrations] All migrations and seed users completed.");
