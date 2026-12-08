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

public sealed record UpsertConfigRequest(string ConfigValue, string? Description);

public sealed record UpsertDepartmentRequest(
    string Code,
    string Name,
    string DeptType,        // OUTPATIENT / INPATIENT / BOTH / TECH / ADMIN
    string? PinyinCode,
    bool IsActive);

public sealed record UpsertWardRequest(
    string Code,
    string Name,
    long? DeptId,
    bool IsActive);

public sealed record CreateBedRequest(long WardId, string BedNo);

public sealed record UpsertStaffRequest(
    string StaffNo,
    string Name,
    string StaffType,       // DOCTOR / NURSE / PHARMACIST / CASHIER / ADMIN
    string? Title,
    long? DeptId,
    long? WardId,
    string? YbPractitionerCode,
    bool IsActive);

public sealed record UpsertDrugRequest(
    string DrugCode,
    string Name,
    string? PinyinCode,
    string DrugCategory,
    string? Spec,
    string? DosageForm,
    string PackUnit,
    string BaseUnit,
    decimal PackRatio,
    decimal RetailPrice,
    string MrFeeCategory,
    bool IsAntibiotic,
    bool IsActive);

public sealed record UpsertChargeItemRequest(
    string ItemCode,
    string Name,
    string? PinyinCode,
    string ItemCategory,
    string Unit,
    decimal UnitPrice,
    string MrFeeCategory,
    long? DefaultExecDeptId,
    string? LisPanelCode,
    bool IsActive);

public sealed record UpsertOrderTemplateRequest(
    string Name,
    string? PinyinCode,
    string Scope,
    long? DeptId,
    JsonElement ItemsJson,
    bool IsActive);

public static class DictionaryEndpoints
{
    public static RouteGroupBuilder MapDictionaryEndpoints(this RouteGroupBuilder api)
    {
        var sys = api.MapGroup("/sys").WithTags("Organization & System").RequireAuthorization();

        // 科室维护（支持包含停用科室查询、新建、编辑/启停）
        sys.MapGet("/departments/all", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT id, code, name, dept_type AS "deptType", pinyin_code AS "pinyinCode", is_active AS "isActive"
                FROM sys_dept
                ORDER BY is_active DESC, code ASC;
                """, cancellationToken: ct));
            return Results.Ok(rows);
        });

        sys.MapPost("/departments", async (UpsertDepartmentRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.Name))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "科室编码和名称不能为空。", 400);
            }
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO sys_dept (code, name, dept_type, pinyin_code, is_active, updated_at)
                VALUES (@Code, @Name, @DeptType, @PinyinCode, @IsActive, NOW())
                RETURNING id;
                """, new
            {
                Code = req.Code.Trim(),
                Name = req.Name.Trim(),
                DeptType = req.DeptType.Trim().ToUpperInvariant(),
                PinyinCode = string.IsNullOrWhiteSpace(req.PinyinCode) ? null : req.PinyinCode.Trim().ToUpperInvariant(),
                req.IsActive
            }, cancellationToken: ct));
            return Results.Created($"/api/v1/sys/departments/{id}", new { id });
        }).RequireAnyPermission("dict:manage");

        sys.MapPut("/departments/{id:long}", async (long id, UpsertDepartmentRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var affected = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE sys_dept
                SET name = @Name, dept_type = @DeptType, pinyin_code = @PinyinCode, is_active = @IsActive, updated_at = NOW()
                WHERE id = @Id;
                """, new
            {
                Id = id,
                Name = req.Name.Trim(),
                DeptType = req.DeptType.Trim().ToUpperInvariant(),
                PinyinCode = string.IsNullOrWhiteSpace(req.PinyinCode) ? null : req.PinyinCode.Trim().ToUpperInvariant(),
                req.IsActive
            }, cancellationToken: ct));
            if (affected == 0) throw new BusinessException(ErrorCodes.NotFound, "科室不存在", $"未找到科室 ID={id}。", 404);
            return Results.Ok(new { id });
        }).RequireAnyPermission("dict:manage");

        // 病区与床位维护
        sys.MapPost("/wards", async (UpsertWardRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.Name))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "病区编码和名称不能为空。", 400);
            }
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO sys_ward (code, name, dept_id, is_active, updated_at)
                VALUES (@Code, @Name, @DeptId, @IsActive, NOW())
                RETURNING id;
                """, new { Code = req.Code.Trim(), Name = req.Name.Trim(), req.DeptId, req.IsActive }, cancellationToken: ct));
            return Results.Created($"/api/v1/sys/wards/{id}", new { id });
        }).RequireAnyPermission("dict:manage");

        sys.MapPost("/beds", async (CreateBedRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.BedNo))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "床号不能为空。", 400);
            }
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO sys_bed (ward_id, bed_no, bed_status, is_active)
                VALUES (@WardId, @BedNo, 'VACANT', TRUE)
                RETURNING id;
                """, new { req.WardId, BedNo = req.BedNo.Trim() }, cancellationToken: ct));
            return Results.Created($"/api/v1/sys/beds/{id}", new { id });
        }).RequireAnyPermission("dict:manage");

        // 员工维护
        sys.MapPost("/staff", async (UpsertStaffRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.StaffNo) || string.IsNullOrWhiteSpace(req.Name))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "员工工号和姓名不能为空。", 400);
            }
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO sys_staff (staff_no, name, staff_type, title, dept_id, ward_id, yb_practitioner_code, is_active, updated_at)
                VALUES (@StaffNo, @Name, @StaffType, @Title, @DeptId, @WardId, @YbCode, @IsActive, NOW())
                RETURNING id;
                """, new
            {
                StaffNo = req.StaffNo.Trim(),
                Name = req.Name.Trim(),
                StaffType = req.StaffType.Trim().ToUpperInvariant(),
                req.Title,
                req.DeptId,
                req.WardId,
                YbCode = req.YbPractitionerCode,
                req.IsActive
            }, cancellationToken: ct));
            return Results.Created($"/api/v1/sys/staff/{id}", new { id });
        }).RequireAnyPermission("dict:manage");

        sys.MapPut("/staff/{id:long}", async (long id, UpsertStaffRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var affected = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE sys_staff
                SET name = @Name, staff_type = @StaffType, title = @Title, dept_id = @DeptId,
                    ward_id = @WardId, yb_practitioner_code = @YbCode, is_active = @IsActive, updated_at = NOW()
                WHERE id = @Id;
                """, new
            {
                Id = id,
                Name = req.Name.Trim(),
                StaffType = req.StaffType.Trim().ToUpperInvariant(),
                req.Title,
                req.DeptId,
                req.WardId,
                YbCode = req.YbPractitionerCode,
                req.IsActive
            }, cancellationToken: ct));
            if (affected == 0) throw new BusinessException(ErrorCodes.NotFound, "员工不存在", $"未找到员工 ID={id}。", 404);
            return Results.Ok(new { id });
        }).RequireAnyPermission("dict:manage");

        sys.MapGet("/staff", async (string? q, long? deptId, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT s.id, s.staff_no AS "staffNo", s.name, s.staff_type AS "staffType",
                       s.title, s.dept_id AS "deptId", d.name AS "deptName",
                       s.ward_id AS "wardId", w.name AS "wardName",
                       s.yb_practitioner_code AS "ybPractitionerCode", s.is_active AS "isActive"
                FROM sys_staff s
                LEFT JOIN sys_dept d ON d.id = s.dept_id
                LEFT JOIN sys_ward w ON w.id = s.ward_id
                WHERE (@DeptId IS NULL OR s.dept_id = @DeptId)
                  AND (@Q IS NULL OR s.name ILIKE '%' || @Q || '%' OR s.staff_no ILIKE '%' || @Q || '%')
                ORDER BY s.staff_no
                LIMIT 200;
                """, new { Q = string.IsNullOrWhiteSpace(q) ? null : q.Trim(), DeptId = deptId }, cancellationToken: ct));
            return Results.Ok(rows);
        });

        sys.MapPut("/configs/{key}", async (
            string key,
            UpsertConfigRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.ConfigValue))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "配置值不能为空。", 400);
            }

            long.TryParse(principal.FindFirstValue("staff_id"), out var staffId);
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var updated = await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO sys_config (config_key, config_value, description, updated_by, updated_at)
                VALUES (@Key, @Value, @Desc, @UpdatedBy, NOW())
                ON CONFLICT (config_key) DO UPDATE
                SET config_value = EXCLUDED.config_value,
                    description = COALESCE(EXCLUDED.description, sys_config.description),
                    updated_by = EXCLUDED.updated_by,
                    updated_at = NOW();
                """, new
            {
                Key = key.Trim(),
                Value = req.ConfigValue.Trim(),
                Desc = req.Description,
                UpdatedBy = staffId > 0 ? staffId : (long?)null
            }, cancellationToken: ct));

            return Results.Ok(new { configKey = key.Trim(), configValue = req.ConfigValue.Trim(), updated });
        }).RequireAnyPermission("dict:manage");

        var dict = api.MapGroup("/dict").WithTags("Dictionary Center").RequireAuthorization();

        // 1. 药品字典
        dict.MapGet("/drugs", async (
            string? q,
            string? category,
            bool? activeOnly,
            int? page,
            int? pageSize,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            var ps = Math.Clamp(pageSize ?? 30, 1, 200);
            var offset = (p - 1) * ps;
            var keyword = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
            var cat = string.IsNullOrWhiteSpace(category) ? null : category.Trim().ToUpperInvariant();
            var onlyActive = activeOnly ?? true;

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            const string whereSql = """
                WHERE (@OnlyActive = FALSE OR is_active = TRUE)
                  AND (@Category IS NULL OR drug_category = @Category)
                  AND (@Keyword IS NULL OR name ILIKE '%' || @Keyword || '%'
                       OR pinyin_code ILIKE '%' || @Keyword || '%'
                       OR drug_code ILIKE '%' || @Keyword || '%')
                """;

            var total = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*)::int FROM dict_drug {whereSql};",
                new { OnlyActive = onlyActive, Category = cat, Keyword = keyword }, cancellationToken: ct));

            var items = await conn.QueryAsync(new CommandDefinition($"""
                SELECT id, drug_code AS "drugCode", name, pinyin_code AS "pinyinCode",
                       drug_category AS "drugCategory", spec, dosage_form AS "dosageForm",
                       pack_unit AS "packUnit", base_unit AS "baseUnit", pack_ratio AS "packRatio",
                       retail_price AS "retailPrice", mr_fee_category AS "mrFeeCategory",
                       is_antibiotic AS "isAntibiotic", is_active AS "isActive", updated_at AS "updatedAt"
                FROM dict_drug
                {whereSql}
                ORDER BY id
                LIMIT @Limit OFFSET @Offset;
                """, new { OnlyActive = onlyActive, Category = cat, Keyword = keyword, Limit = ps, Offset = offset }, cancellationToken: ct));

            return Results.Ok(new { total, page = p, pageSize = ps, items });
        });

        dict.MapPost("/drugs", async (UpsertDrugRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.DrugCode) || string.IsNullOrWhiteSpace(req.Name))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "药品编码和名称不能为空。", 400);
            }
            if (req.PackRatio <= 0 || req.RetailPrice < 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "换算比必须大于 0 且单价不可为负。", 400);
            }

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO dict_drug
                    (drug_code, name, pinyin_code, drug_category, spec, dosage_form, pack_unit, base_unit, pack_ratio, retail_price, mr_fee_category, is_antibiotic, is_active, updated_at)
                VALUES
                    (@DrugCode, @Name, @PinyinCode, @DrugCategory, @Spec, @DosageForm, @PackUnit, @BaseUnit, @PackRatio, @RetailPrice, @MrFeeCategory, @IsAntibiotic, @IsActive, NOW())
                RETURNING id;
                """, req, cancellationToken: ct));
            return Results.Created($"/api/v1/dict/drugs/{id}", new { id });
        });

        dict.MapPut("/drugs/{id:long}", async (long id, UpsertDrugRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var affected = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dict_drug
                SET name = @Name,
                    pinyin_code = @PinyinCode,
                    drug_category = @DrugCategory,
                    spec = @Spec,
                    dosage_form = @DosageForm,
                    pack_unit = @PackUnit,
                    base_unit = @BaseUnit,
                    pack_ratio = @PackRatio,
                    retail_price = @RetailPrice,
                    mr_fee_category = @MrFeeCategory,
                    is_antibiotic = @IsAntibiotic,
                    is_active = @IsActive,
                    updated_at = NOW()
                WHERE id = @Id;
                """, new
            {
                Id = id,
                req.Name,
                req.PinyinCode,
                req.DrugCategory,
                req.Spec,
                req.DosageForm,
                req.PackUnit,
                req.BaseUnit,
                req.PackRatio,
                req.RetailPrice,
                req.MrFeeCategory,
                req.IsAntibiotic,
                req.IsActive
            }, cancellationToken: ct));

            if (affected == 0)
            {
                throw new BusinessException(ErrorCodes.NotFound, "药品不存在", $"未找到 ID={id} 的药品记录。", 404);
            }
            return Results.Ok(new { id });
        });

        // 2. 诊疗收费项目字典
        dict.MapGet("/charge-items", async (
            string? q,
            string? category,
            bool? activeOnly,
            int? page,
            int? pageSize,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            var ps = Math.Clamp(pageSize ?? 30, 1, 200);
            var offset = (p - 1) * ps;
            var keyword = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
            var cat = string.IsNullOrWhiteSpace(category) ? null : category.Trim().ToUpperInvariant();
            var onlyActive = activeOnly ?? true;

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            const string whereSql = """
                WHERE (@OnlyActive = FALSE OR c.is_active = TRUE)
                  AND (@Category IS NULL OR c.item_category = @Category)
                  AND (@Keyword IS NULL OR c.name ILIKE '%' || @Keyword || '%'
                       OR c.pinyin_code ILIKE '%' || @Keyword || '%'
                       OR c.item_code ILIKE '%' || @Keyword || '%')
                """;

            var total = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*)::int FROM dict_charge_item c {whereSql};",
                new { OnlyActive = onlyActive, Category = cat, Keyword = keyword }, cancellationToken: ct));

            var items = await conn.QueryAsync(new CommandDefinition($"""
                SELECT c.id, c.item_code AS "itemCode", c.name, c.pinyin_code AS "pinyinCode",
                       c.item_category AS "itemCategory", c.unit, c.unit_price AS "unitPrice",
                       c.mr_fee_category AS "mrFeeCategory",
                       c.default_exec_dept_id AS "defaultExecDeptId", d.name AS "defaultExecDeptName",
                       c.lis_panel_code AS "lisPanelCode", c.is_active AS "isActive", c.updated_at AS "updatedAt"
                FROM dict_charge_item c
                LEFT JOIN sys_dept d ON d.id = c.default_exec_dept_id
                {whereSql}
                ORDER BY c.id
                LIMIT @Limit OFFSET @Offset;
                """, new { OnlyActive = onlyActive, Category = cat, Keyword = keyword, Limit = ps, Offset = offset }, cancellationToken: ct));

            return Results.Ok(new { total, page = p, pageSize = ps, items });
        });

        dict.MapPost("/charge-items", async (UpsertChargeItemRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.ItemCode) || string.IsNullOrWhiteSpace(req.Name))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "项目编码和名称不能为空。", 400);
            }
            if (req.UnitPrice < 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "项目单价不可为负。", 400);
            }

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO dict_charge_item
                    (item_code, name, pinyin_code, item_category, unit, unit_price, mr_fee_category, default_exec_dept_id, lis_panel_code, is_active, updated_at)
                VALUES
                    (@ItemCode, @Name, @PinyinCode, @ItemCategory, @Unit, @UnitPrice, @MrFeeCategory, @DefaultExecDeptId, @LisPanelCode, @IsActive, NOW())
                RETURNING id;
                """, req, cancellationToken: ct));
            return Results.Created($"/api/v1/dict/charge-items/{id}", new { id });
        });

        dict.MapPut("/charge-items/{id:long}", async (long id, UpsertChargeItemRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var affected = await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE dict_charge_item
                SET name = @Name,
                    pinyin_code = @PinyinCode,
                    item_category = @ItemCategory,
                    unit = @Unit,
                    unit_price = @UnitPrice,
                    mr_fee_category = @MrFeeCategory,
                    default_exec_dept_id = @DefaultExecDeptId,
                    lis_panel_code = @LisPanelCode,
                    is_active = @IsActive,
                    updated_at = NOW()
                WHERE id = @Id;
                """, new
            {
                Id = id,
                req.Name,
                req.PinyinCode,
                req.ItemCategory,
                req.Unit,
                req.UnitPrice,
                req.MrFeeCategory,
                req.DefaultExecDeptId,
                req.LisPanelCode,
                req.IsActive
            }, cancellationToken: ct));

            if (affected == 0)
            {
                throw new BusinessException(ErrorCodes.NotFound, "诊疗项目不存在", $"未找到 ID={id} 的诊疗项目。", 404);
            }
            return Results.Ok(new { id });
        });

        // 3. 个人/科室/全院医嘱与处方组套模板
        dict.MapGet("/order-templates", async (
            string? q,
            string? scope,
            long? deptId,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var keyword = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
            var sc = string.IsNullOrWhiteSpace(scope) ? null : scope.Trim().ToUpperInvariant();
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync<OrderTemplateRow>(new CommandDefinition("""
                SELECT t.id AS Id, t.name AS Name, t.pinyin_code AS PinyinCode, t.scope AS Scope,
                       t.owner_staff_id AS OwnerStaffId, s.name AS OwnerStaffName,
                       t.dept_id AS DeptId, d.name AS DeptName,
                       t.items_json::text AS ItemsJsonText,
                       t.is_active AS IsActive, t.created_at AS CreatedAt
                FROM dict_order_template t
                LEFT JOIN sys_dept d ON d.id = t.dept_id
                LEFT JOIN sys_staff s ON s.id = t.owner_staff_id
                WHERE t.is_active = TRUE
                  AND (@Scope IS NULL OR t.scope = @Scope)
                  AND (@DeptId IS NULL OR t.dept_id = @DeptId OR t.scope = 'HOSPITAL')
                  AND (@Keyword IS NULL OR t.name ILIKE '%' || @Keyword || '%' OR t.pinyin_code ILIKE '%' || @Keyword || '%')
                ORDER BY t.id;
                """, new { Scope = sc, DeptId = deptId, Keyword = keyword }, cancellationToken: ct));

            var result = rows.Select(r => new
            {
                r.Id,
                r.Name,
                r.PinyinCode,
                r.Scope,
                r.OwnerStaffId,
                r.OwnerStaffName,
                r.DeptId,
                r.DeptName,
                items = JsonDocument.Parse(r.ItemsJsonText).RootElement.Clone(),
                r.IsActive,
                r.CreatedAt
            });
            return Results.Ok(result);
        });

        dict.MapPost("/order-templates", async (
            UpsertOrderTemplateRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "组套名称不能为空。", 400);
            }
            long.TryParse(principal.FindFirstValue("staff_id"), out var staffId);
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO dict_order_template (name, pinyin_code, scope, owner_staff_id, dept_id, items_json, is_active)
                VALUES (@Name, @PinyinCode, @Scope, @OwnerStaffId, @DeptId, CAST(@ItemsJson AS jsonb), @IsActive)
                RETURNING id;
                """, new
            {
                req.Name,
                req.PinyinCode,
                Scope = req.Scope.ToUpperInvariant(),
                OwnerStaffId = staffId > 0 ? staffId : (long?)null,
                req.DeptId,
                ItemsJson = req.ItemsJson.GetRawText(),
                req.IsActive
            }, cancellationToken: ct));
            return Results.Created($"/api/v1/dict/order-templates/{id}", new { id });
        });

        // 4. 医保目录对照
        dict.MapGet("/yb-mappings", async (
            string? q,
            string? localType,
            int? page,
            int? pageSize,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            var ps = Math.Clamp(pageSize ?? 30, 1, 200);
            var offset = (p - 1) * ps;
            var keyword = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
            var lt = string.IsNullOrWhiteSpace(localType) ? null : localType.Trim().ToUpperInvariant();

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            const string whereSql = """
                WHERE (@LocalType IS NULL OR local_type = @LocalType)
                  AND (@Keyword IS NULL OR local_code ILIKE '%' || @Keyword || '%'
                       OR yb_code ILIKE '%' || @Keyword || '%'
                       OR yb_name ILIKE '%' || @Keyword || '%')
                """;

            var total = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*)::int FROM dict_yb_mapping {whereSql};",
                new { LocalType = lt, Keyword = keyword }, cancellationToken: ct));

            var items = await conn.QueryAsync(new CommandDefinition($"""
                SELECT id, local_type AS "localType", local_code AS "localCode",
                       yb_code AS "ybCode", yb_name AS "ybName", yb_level AS "ybLevel",
                       self_pay_ratio AS "selfPayRatio", effective_from AS "effectiveFrom", effective_to AS "effectiveTo"
                FROM dict_yb_mapping
                {whereSql}
                ORDER BY id
                LIMIT @Limit OFFSET @Offset;
                """, new { LocalType = lt, Keyword = keyword, Limit = ps, Offset = offset }, cancellationToken: ct));

            return Results.Ok(new { total, page = p, pageSize = ps, items });
        });

        // 5. 数据字典统计总览（供前端工作台与迁移核对使用）
        dict.MapGet("/summary", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var summary = await conn.QuerySingleAsync<DictSummaryDto>(new CommandDefinition("""
                SELECT
                    (SELECT COUNT(*)::int FROM sys_dept WHERE is_active = TRUE) AS DeptCount,
                    (SELECT COUNT(*)::int FROM sys_staff WHERE is_active = TRUE) AS StaffCount,
                    (SELECT COUNT(*)::int FROM dict_drug WHERE is_active = TRUE) AS DrugCount,
                    (SELECT COUNT(*)::int FROM dict_charge_item WHERE is_active = TRUE) AS ChargeItemCount,
                    (SELECT COUNT(*)::int FROM dict_order_template WHERE is_active = TRUE) AS TemplateCount,
                    (SELECT COUNT(*)::int FROM dict_yb_mapping) AS YbMappingCount,
                    (SELECT COUNT(*)::int FROM pat_patient) AS PatientCount,
                    (SELECT COUNT(*)::int FROM inv_stock_batch) AS StockBatchCount;
                """, cancellationToken: ct));
            return Results.Ok(summary);
        });

        return api;
    }

    private sealed class OrderTemplateRow
    {
        public long Id { get; init; }
        public string Name { get; init; } = "";
        public string? PinyinCode { get; init; }
        public string Scope { get; init; } = "";
        public long? OwnerStaffId { get; init; }
        public string? OwnerStaffName { get; init; }
        public long? DeptId { get; init; }
        public string? DeptName { get; init; }
        public string ItemsJsonText { get; init; } = "[]";
        public bool IsActive { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
    }

    private sealed class DictSummaryDto
    {
        public int DeptCount { get; init; }
        public int StaffCount { get; init; }
        public int DrugCount { get; init; }
        public int ChargeItemCount { get; init; }
        public int TemplateCount { get; init; }
        public int YbMappingCount { get; init; }
        public int PatientCount { get; init; }
        public int StockBatchCount { get; init; }
    }
}
