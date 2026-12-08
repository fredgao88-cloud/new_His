using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using NewHis.Modules.Billing;
using NewHis.Modules.Emr;
using NewHis.Modules.Identity;
using NewHis.Modules.Inpatient;
using NewHis.Modules.Integration;
using NewHis.Modules.Orders;
using NewHis.Modules.Outpatient;
using NewHis.Modules.Patients;
using NewHis.Modules.Pharmacy;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;
using NewHis.SharedKernel.Idempotency;

var builder = WebApplication.CreateBuilder(args);

var connStr = Environment.GetEnvironmentVariable("NEWHIS_DB_CONNECTION")
    ?? builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Database connection string 'Default' is not configured.");

builder.Services.AddSingleton<IDbConnectionFactory>(_ => new NpgsqlConnectionFactory(connStr));
builder.Services.AddScoped<IdempotencyStore>();

// Register all 9 modular monolith domains
builder.Services
    .AddIdentityModule()
    .AddPatientsModule()
    .AddOutpatientModule()
    .AddInpatientModule()
    .AddOrdersModule()
    .AddBillingModule()
    .AddPharmacyModule()
    .AddEmrModule()
    .AddIntegrationModule();

// JWT Authentication
var jwtKey = builder.Configuration["Jwt:SecretKey"] ?? "NewHis-Dev-Only-Jwt-Secret-Key-Change-In-Prod-2026!";
var jwtIssuer = builder.Configuration["Jwt:Issuer"] ?? "NewHis";
var jwtAudience = builder.Configuration["Jwt:Audience"] ?? "NewHis.Web";

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtIssuer,
            ValidAudience = jwtAudience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    });

builder.Services.AddAuthorization();

// CORS
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173", "http://127.0.0.1:5173"];
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

// OpenAPI / Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "New HIS API",
        Version = "v1",
        Description = "新 HIS 模块化单体后端 API（V0.4 封版基线）"
    });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Example: \"Bearer {token}\"",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// Correlation ID middleware
app.Use(async (ctx, next) =>
{
    var traceId = ctx.Request.Headers["X-Correlation-Id"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(traceId))
    {
        traceId = Guid.NewGuid().ToString("D");
    }
    ctx.Items["TraceId"] = traceId;
    ctx.Response.Headers["X-Correlation-Id"] = traceId;
    await next();
});

// RFC 9457 Problem Details global exception handler
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (BusinessException ex)
    {
        var traceId = ctx.Items["TraceId"]?.ToString() ?? ctx.TraceIdentifier;
        ctx.Response.StatusCode = ex.StatusCode;
        ctx.Response.ContentType = "application/problem+json";
        var payload = new
        {
            type = $"https://his.internal/errors/{ex.Code}",
            title = ex.Title,
            status = ex.StatusCode,
            code = ex.Code,
            detail = ex.Message,
            traceId
        };
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
    catch (Exception ex)
    {
        var traceId = ctx.Items["TraceId"]?.ToString() ?? ctx.TraceIdentifier;
        app.Logger.LogError(ex, "Unhandled exception. TraceId={TraceId}", traceId);
        ctx.Response.StatusCode = 500;
        ctx.Response.ContentType = "application/problem+json";
        var payload = new
        {
            type = "https://his.internal/errors/INTERNAL_SERVER_ERROR",
            title = "系统内部错误",
            status = 500,
            code = "INTERNAL_SERVER_ERROR",
            detail = app.Environment.IsDevelopment() ? ex.Message : "服务处理请求时发生异常，请联系信息科。",
            traceId
        };
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
});

app.UseCors();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "New HIS API v1");
    });
}

app.UseAuthentication();
app.UseAuthorization();

// Health check endpoint (verifies live PostgreSQL connection + schema tables)
app.MapGet("/health", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
{
    await using var conn = await dbFactory.OpenConnectionAsync(ct);
    var tableCount = await conn.ExecuteScalarAsync<int>(
        new CommandDefinition("""
            SELECT COUNT(*)::int
            FROM information_schema.tables
            WHERE table_schema = 'public' AND table_type = 'BASE TABLE';
            """, cancellationToken: ct));

    return Results.Ok(new
    {
        status = "Healthy",
        service = "NewHis.Api",
        baseline = "V0.4",
        database = "PostgreSQL",
        tableCount,
        timestamp = DateTimeOffset.Now
    });
}).AllowAnonymous().WithTags("System");

var apiV1 = app.MapGroup("/api/v1");
apiV1
    .MapIdentityEndpoints()
    .MapPatientsEndpoints()
    .MapOutpatientEndpoints()
    .MapInpatientEndpoints()
    .MapOrdersEndpoints()
    .MapBillingEndpoints()
    .MapPharmacyEndpoints()
    .MapEmrEndpoints()
    .MapIntegrationEndpoints();

app.Run();
