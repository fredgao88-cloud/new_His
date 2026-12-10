using System.Security.Claims;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;
using NewHis.SharedKernel.Idempotency;

namespace NewHis.Modules.Patients;

public sealed record CreatePatientRequest(
    string Name,
    string? PinyinCode,
    string Gender,
    DateTime? BirthDate,
    string? IdCardNo,
    string? Phone,
    string? Address,
    string? DefaultFeeType,
    string? Mrn);

public sealed record UpdatePatientRequest(
    string? Phone,
    string? Address,
    DateTime? BirthDate,
    string? DefaultFeeType);

public static class PatientsModule
{
    public static IServiceCollection AddPatientsModule(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapPatientsEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/patients").WithTags("Patients").RequireAuthorization();

        group.MapGet("/", async (string? q, int? pageSize, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            var keyword = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
            var limit = Math.Clamp(pageSize ?? 30, 1, 100);
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT id, mrn, name, pinyin_code AS "pinyinCode", gender,
                       birth_date AS "birthDate", id_card_no AS "idCardNo",
                       phone, address, default_fee_type AS "defaultFeeType",
                       yb_psn_no AS "ybPsnNo", yb_insutype AS "ybInsutype",
                       yb_insuplc_admdvs AS "ybInsuplcAdmdvs", created_at AS "createdAt"
                FROM pat_patient
                WHERE merged_to_patient_id IS NULL
                  AND (@Keyword IS NULL
                       OR name ILIKE '%' || @Keyword || '%'
                       OR pinyin_code ILIKE '%' || @Keyword || '%'
                       OR mrn ILIKE '%' || @Keyword || '%'
                       OR id_card_no ILIKE '%' || @Keyword || '%'
                       OR phone ILIKE '%' || @Keyword || '%')
                ORDER BY mrn DESC, id DESC
                LIMIT @Limit;
                """, new { Keyword = keyword, Limit = limit }, cancellationToken: ct));
            return Results.Ok(rows);
        });

        group.MapPost("/", async (
            CreatePatientRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            IdempotencyStore idemStore,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "患者姓名不能为空。", 400);
            }

            var actorUserId = GetActorUserId(principal);
            var idemKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
            Guid? leaseToken = null;
            if (!string.IsNullOrWhiteSpace(idemKey))
            {
                var hash = IdempotencyStore.ComputeRequestHash(JsonSerializer.Serialize(req));
                var acq = await idemStore.AcquireAsync(actorUserId, idemKey, "POST /api/v1/patients", hash, 60, ct);
                if (acq.IsReplay && acq.CachedBodyJson is not null)
                {
                    return Results.Content(acq.CachedBodyJson, "application/json", statusCode: acq.CachedStatus ?? 201);
                }
                leaseToken = acq.LeaseToken;
            }

            try
            {
                await using var conn = await dbFactory.OpenConnectionAsync(ct);
                var idCard = string.IsNullOrWhiteSpace(req.IdCardNo) ? null : req.IdCardNo.Trim().ToUpperInvariant();
                if (idCard is not null)
                {
                    var dupId = await conn.ExecuteScalarAsync<long?>(
                        new CommandDefinition("SELECT id FROM pat_patient WHERE id_card_no = @IdCard;", new { IdCard = idCard }, cancellationToken: ct));
                    if (dupId.HasValue)
                    {
                        throw new BusinessException(ErrorCodes.ValidationFailed, "患者已存在", $"身份证号 {idCard} 已建档（患者 ID={dupId.Value}），请直接检索选用。", 409);
                    }
                }

                var mrn = string.IsNullOrWhiteSpace(req.Mrn)
                    ? $"M{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}"
                    : req.Mrn.Trim();

                var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO pat_patient (mrn, name, pinyin_code, gender, birth_date, id_card_no, phone, address, default_fee_type)
                    VALUES (@Mrn, @Name, @Pinyin, @Gender, @BirthDate, @IdCard, @Phone, @Address, @FeeType)
                    RETURNING id;
                    """, new
                {
                    Mrn = mrn,
                    Name = req.Name.Trim(),
                    Pinyin = string.IsNullOrWhiteSpace(req.PinyinCode) ? null : req.PinyinCode.Trim().ToUpperInvariant(),
                    Gender = string.IsNullOrWhiteSpace(req.Gender) ? "U" : req.Gender.Trim().ToUpperInvariant(),
                    req.BirthDate,
                    IdCard = idCard,
                    Phone = string.IsNullOrWhiteSpace(req.Phone) ? null : req.Phone.Trim(),
                    Address = string.IsNullOrWhiteSpace(req.Address) ? null : req.Address.Trim(),
                    FeeType = string.IsNullOrWhiteSpace(req.DefaultFeeType) ? "SELF_PAY" : req.DefaultFeeType.Trim().ToUpperInvariant()
                }, cancellationToken: ct));

                var respObj = new { id, mrn, name = req.Name.Trim() };
                if (!string.IsNullOrWhiteSpace(idemKey) && leaseToken.HasValue)
                {
                    await idemStore.CompleteAsync(actorUserId, idemKey, leaseToken.Value, 201, JsonSerializer.Serialize(respObj), ct);
                }
                return Results.Created($"/api/v1/patients/{id}", respObj);
            }
            catch
            {
                if (!string.IsNullOrWhiteSpace(idemKey) && leaseToken.HasValue)
                {
                    await idemStore.FailAsync(actorUserId, idemKey, leaseToken.Value, ct);
                }
                throw;
            }
        });

        group.MapPut("/{id:long}", async (
            long id,
            UpdatePatientRequest req,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var updated = await conn.QuerySingleOrDefaultAsync(new CommandDefinition("""
                UPDATE pat_patient
                SET phone = COALESCE(@Phone, phone),
                    address = COALESCE(@Address, address),
                    birth_date = COALESCE(@BirthDate, birth_date),
                    default_fee_type = COALESCE(@FeeType, default_fee_type),
                    updated_at = NOW()
                WHERE id = @Id
                RETURNING id, mrn, name, pinyin_code AS "pinyinCode", gender,
                          birth_date AS "birthDate", id_card_no AS "idCardNo",
                          phone, address, default_fee_type AS "defaultFeeType",
                          yb_psn_no AS "ybPsnNo", yb_insutype AS "ybInsutype",
                          yb_insuplc_admdvs AS "ybInsuplcAdmdvs";
                """, new
            {
                Id = id,
                Phone = req.Phone is null ? null : req.Phone.Trim(),
                Address = req.Address is null ? null : req.Address.Trim(),
                req.BirthDate,
                FeeType = string.IsNullOrWhiteSpace(req.DefaultFeeType) ? null : req.DefaultFeeType.Trim().ToUpperInvariant()
            }, cancellationToken: ct));

            if (updated is null)
            {
                throw new BusinessException(ErrorCodes.NotFound, "患者不存在", $"未找到患者 ID={id}。", 404);
            }
            return Results.Ok(updated);
        });

        return api;
    }

    private static long GetActorUserId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("sub") ?? p.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;
}
