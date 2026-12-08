using Dapper;
using Microsoft.Data.SqlClient;
using NewHis.LegacyMigrator;
using Npgsql;

var legacyConnStr = Environment.GetEnvironmentVariable("LEGACY_HIS_CONNECTION")
    ?? "Server=127.0.0.1,11433;Database=his;User Id=sa;Password=CHANGE_ME_LOCAL_ONLY;TrustServerCertificate=True;ApplicationIntent=ReadOnly;";
var pgConnStr = Environment.GetEnvironmentVariable("NEWHIS_DB_CONNECTION")
    ?? "Host=127.0.0.1;Port=5432;Database=newhis;Username=postgres;Password=postgres";

if (args.Contains("--restore-state", StringComparer.OrdinalIgnoreCase))
{
    await using var sqlStateConn = new SqlConnection(legacyConnStr);
    await sqlStateConn.OpenAsync();
    await using var pgStateConn = new NpgsqlConnection(pgConnStr);
    await pgStateConn.OpenAsync();
    await LegacyStateRestorer.RunAsync(sqlStateConn, pgStateConn);
    return;
}

Console.WriteLine("======================================================================");
Console.WriteLine(" New HIS Stage 1 Read-Only Legacy Migration & Reconciliation Runner");
Console.WriteLine("======================================================================");

await using var sqlConn = new SqlConnection(legacyConnStr);
await sqlConn.OpenAsync();
await using var pgConn = new NpgsqlConnection(pgConnStr);
await pgConn.OpenAsync();

// 1. 科室迁移 (his_ks -> sys_dept)
Console.WriteLine("\n[Batch 1] Migrating departments (his_ks -> sys_dept)...");
var legacyDepts = (await sqlConn.QueryAsync<LegacyDeptRow>("""
    SELECT ksid, LTRIM(RTRIM(ISNULL(ksname, ''))) AS ksname,
           ISNULL(ismz, 0) AS ismz, ISNULL(isbq, 0) AS isbq,
           ISNULL(isyj, 0) AS isyj, ISNULL(isstop, 0) AS isstop
    FROM his_ks
    WHERE ISNULL(LTRIM(RTRIM(ksname)), '') <> ''
    ORDER BY ksid;
    """)).ToList();

var legacyDeptIdToPgId = new Dictionary<int, long>();
var deptUpserted = 0;
foreach (var d in legacyDepts)
{
    var code = $"KS{d.ksid:D2}";
    var deptType = d.isyj ? "TECH" : (d.ismz && d.isbq) ? "BOTH" : d.ismz ? "OUTPATIENT" : d.isbq ? "INPATIENT" : "ADMIN";
    var isActive = !d.isstop;

    // 若按名称已存在种子科室，则直接关联；否则按 code 幂等写入
    var existingId = await pgConn.ExecuteScalarAsync<long?>(
        "SELECT id FROM sys_dept WHERE name = @Name OR code = @Code LIMIT 1;",
        new { Name = d.ksname, Code = code });

    if (existingId.HasValue)
    {
        legacyDeptIdToPgId[d.ksid] = existingId.Value;
    }
    else
    {
        var newId = await pgConn.ExecuteScalarAsync<long>("""
            INSERT INTO sys_dept (code, name, dept_type, is_active)
            VALUES (@Code, @Name, @DeptType, @IsActive)
            ON CONFLICT (code) DO UPDATE SET name = EXCLUDED.name, dept_type = EXCLUDED.dept_type, is_active = EXCLUDED.is_active, updated_at = NOW()
            RETURNING id;
            """, new { Code = code, Name = d.ksname, DeptType = deptType, IsActive = isActive });
        legacyDeptIdToPgId[d.ksid] = newId;
        deptUpserted++;
    }
}
Console.WriteLine($"  Source his_ks: {legacyDepts.Count}, Newly upserted: {deptUpserted}, Mapped total: {legacyDeptIdToPgId.Count}");

// 2. 员工迁移 (his_ry -> sys_staff)
Console.WriteLine("\n[Batch 2] Migrating staff (his_ry -> sys_staff)...");
var legacyStaff = (await sqlConn.QueryAsync<LegacyStaffRow>("""
    SELECT ryid, ksid, LTRIM(RTRIM(ISNULL(ryname, ''))) AS ryname,
           LTRIM(RTRIM(ISNULL(zh, ''))) AS zh,
           ISNULL(isys, 0) AS isys, ISNULL(ishs, 0) AS ishs
    FROM his_ry
    WHERE ISNULL(LTRIM(RTRIM(ryname)), '') <> ''
    ORDER BY ryid;
    """)).ToList();

var staffUpserted = 0;
foreach (var s in legacyStaff)
{
    var staffNo = $"HIS{s.ryid:D4}";
    var staffType = s.isys ? "DOCTOR" : s.ishs ? "NURSE" : "ADMIN";
    long? deptId = s.ksid.HasValue && legacyDeptIdToPgId.TryGetValue(s.ksid.Value, out var pgDeptId) ? pgDeptId : null;

    await pgConn.ExecuteAsync("""
        INSERT INTO sys_staff (staff_no, name, staff_type, dept_id, is_active)
        VALUES (@StaffNo, @Name, @StaffType, @DeptId, TRUE)
        ON CONFLICT (staff_no) DO UPDATE
        SET name = EXCLUDED.name, staff_type = EXCLUDED.staff_type, dept_id = COALESCE(EXCLUDED.dept_id, sys_staff.dept_id), updated_at = NOW();
        """, new { StaffNo = staffNo, Name = s.ryname, StaffType = staffType, DeptId = deptId });
    staffUpserted++;
}
Console.WriteLine($"  Source his_ry: {legacyStaff.Count}, Upserted sys_staff: {staffUpserted}");

// 3. 药品字典迁移 (his_ypbm -> dict_drug)
Console.WriteLine("\n[Batch 3] Migrating drug dictionary (his_ypbm -> dict_drug)...");
var legacyDrugs = (await sqlConn.QueryAsync<LegacyDrugRow>("""
    SELECT LTRIM(RTRIM(ISNULL(YPBM, ''))) AS YPBM,
           LTRIM(RTRIM(ISNULL(YPNAME, ''))) AS YPNAME,
           LTRIM(RTRIM(ISNULL(SRM, ''))) AS SRM,
           LTRIM(RTRIM(ISNULL(ggname, ''))) AS ggname,
           LTRIM(RTRIM(ISNULL(jxname, ''))) AS jxname,
           LTRIM(RTRIM(ISNULL(ZDW, ''))) AS ZDW,
           LTRIM(RTRIM(ISNULL(XSDW, ''))) AS XSDW,
           ISNULL(BZL, 1) AS BZL,
           ISNULL(zxdj, ISNULL(wjj, 0)) AS price,
           ISNULL(xmsfid, 1) AS xmsfid,
           ISNULL(iskss, 0) AS iskss
    FROM his_ypbm
    WHERE ISNULL(LTRIM(RTRIM(YPBM)), '') <> '' AND ISNULL(LTRIM(RTRIM(YPNAME)), '') <> '';
    """)).ToList();

var drugCodeToId = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
var drugCatCounts = new Dictionary<string, int>();
await using (var tx = await pgConn.BeginTransactionAsync())
{
    foreach (var d in legacyDrugs)
    {
        var (drugCat, mrCat) = MapDrugCategory(d.xmsfid, d.iskss);
        drugCatCounts[mrCat] = drugCatCounts.GetValueOrDefault(mrCat) + 1;
        var baseUnit = string.IsNullOrWhiteSpace(d.XSDW) ? "盒" : Truncate(d.XSDW, 16);
        var packUnit = string.IsNullOrWhiteSpace(d.ZDW) ? baseUnit : Truncate(d.ZDW, 16);
        var ratio = d.BZL > 0 ? d.BZL : 1m;
        var price = d.price >= 0 ? d.price : 0m;

        var id = await pgConn.ExecuteScalarAsync<long>("""
            INSERT INTO dict_drug
                (drug_code, name, pinyin_code, drug_category, spec, dosage_form, pack_unit, base_unit, pack_ratio, retail_price, mr_fee_category, is_antibiotic, is_active, updated_at)
            VALUES
                (@Code, @Name, @Pinyin, @DrugCat, @Spec, @DosageForm, @PackUnit, @BaseUnit, @Ratio, @Price, @MrCat, @IsAntibiotic, TRUE, NOW())
            ON CONFLICT (drug_code) DO UPDATE
            SET name = EXCLUDED.name,
                pinyin_code = EXCLUDED.pinyin_code,
                drug_category = EXCLUDED.drug_category,
                spec = EXCLUDED.spec,
                dosage_form = EXCLUDED.dosage_form,
                pack_unit = EXCLUDED.pack_unit,
                base_unit = EXCLUDED.base_unit,
                pack_ratio = EXCLUDED.pack_ratio,
                retail_price = EXCLUDED.retail_price,
                mr_fee_category = EXCLUDED.mr_fee_category,
                is_antibiotic = EXCLUDED.is_antibiotic,
                updated_at = NOW()
            RETURNING id;
            """, new
        {
            Code = Truncate(d.YPBM, 64),
            Name = Truncate(d.YPNAME, 150),
            Pinyin = string.IsNullOrWhiteSpace(d.SRM) ? null : Truncate(d.SRM.ToUpperInvariant(), 64),
            DrugCat = drugCat,
            Spec = string.IsNullOrWhiteSpace(d.ggname) ? null : Truncate(d.ggname, 100),
            DosageForm = string.IsNullOrWhiteSpace(d.jxname) ? null : Truncate(d.jxname, 32),
            PackUnit = packUnit,
            BaseUnit = baseUnit,
            Ratio = ratio,
            Price = price,
            MrCat = mrCat,
            IsAntibiotic = d.iskss
        }, transaction: tx);
        drugCodeToId[d.YPBM] = id;
    }
    await tx.CommitAsync();
}
Console.WriteLine($"  Source his_ypbm: {legacyDrugs.Count}, Upserted dict_drug: {drugCodeToId.Count}");
Console.WriteLine($"  Drug mr_fee_category breakdown: {string.Join(", ", drugCatCounts.Select(kv => $"{kv.Key}={kv.Value}"))}");

// 4. 诊疗收费项目迁移 (his_xm -> dict_charge_item)
Console.WriteLine("\n[Batch 4] Migrating charge items (his_xm -> dict_charge_item)...");
var legacyItems = (await sqlConn.QueryAsync<LegacyChargeItemRow>("""
    SELECT LTRIM(RTRIM(ISNULL(xmid, ''))) AS xmid,
           LTRIM(RTRIM(ISNULL(xmbm, ''))) AS xmbm,
           LTRIM(RTRIM(ISNULL(xmname, ''))) AS xmname,
           LTRIM(RTRIM(ISNULL(zjf, ''))) AS zjf,
           ISNULL([money], 0) AS price,
           ksid,
           ISNULL(xmsfid, 20) AS xmsfid,
           LTRIM(RTRIM(ISNULL(dw, ''))) AS dw,
           ISNULL(isyy, 1) AS isyy,
           ISNULL(isgh, 0) AS isgh,
           ISNULL(iscw, 0) AS iscw
    FROM his_xm
    WHERE ISNULL(LTRIM(RTRIM(xmname)), '') <> '';
    """)).ToList();

var itemUpserted = 0;
var itemCatCounts = new Dictionary<string, int>();
await using (var tx = await pgConn.BeginTransactionAsync())
{
    foreach (var it in legacyItems)
    {
        var code = !string.IsNullOrWhiteSpace(it.xmbm) ? it.xmbm : $"XM{it.xmid}";
        if (string.IsNullOrWhiteSpace(code)) continue;
        code = Truncate(code, 64);

        var (itemCat, mrCat) = MapChargeItemCategory(it.xmsfid, it.isgh, it.iscw);
        itemCatCounts[mrCat] = itemCatCounts.GetValueOrDefault(mrCat) + 1;
        long? execDeptId = it.ksid.HasValue && legacyDeptIdToPgId.TryGetValue(it.ksid.Value, out var pgDeptId) ? pgDeptId : null;

        await pgConn.ExecuteAsync("""
            INSERT INTO dict_charge_item
                (item_code, name, pinyin_code, item_category, unit, unit_price, mr_fee_category, default_exec_dept_id, is_active, updated_at)
            VALUES
                (@Code, @Name, @Pinyin, @ItemCat, @Unit, @Price, @MrCat, @ExecDeptId, @IsActive, NOW())
            ON CONFLICT (item_code) DO UPDATE
            SET name = EXCLUDED.name,
                pinyin_code = EXCLUDED.pinyin_code,
                item_category = EXCLUDED.item_category,
                unit = EXCLUDED.unit,
                unit_price = EXCLUDED.unit_price,
                mr_fee_category = EXCLUDED.mr_fee_category,
                default_exec_dept_id = EXCLUDED.default_exec_dept_id,
                is_active = EXCLUDED.is_active,
                updated_at = NOW();
            """, new
        {
            Code = code,
            Name = Truncate(it.xmname, 200),
            Pinyin = string.IsNullOrWhiteSpace(it.zjf) ? null : Truncate(it.zjf.ToUpperInvariant(), 64),
            ItemCat = itemCat,
            Unit = string.IsNullOrWhiteSpace(it.dw) ? "次" : Truncate(it.dw, 16),
            Price = it.price >= 0 ? it.price : 0m,
            MrCat = mrCat,
            ExecDeptId = execDeptId,
            IsActive = it.isyy
        }, transaction: tx);
        itemUpserted++;
    }
    await tx.CommitAsync();
}
Console.WriteLine($"  Source his_xm: {legacyItems.Count}, Upserted dict_charge_item: {itemUpserted}");
Console.WriteLine($"  Charge mr_fee_category breakdown: {string.Join(", ", itemCatCounts.Select(kv => $"{kv.Key}={kv.Value}"))}");

// 5. 医保目录对照迁移 (his_bbyyyb_xmdz -> dict_yb_mapping，仅迁移与本院药品/项目编码匹配或去重后的有效目录)
Console.WriteLine("\n[Batch 5] Migrating YB directory mappings (his_bbyyyb_xmdz -> dict_yb_mapping)...");
var legacyYb = (await sqlConn.QueryAsync<LegacyYbRow>("""
    SELECT DISTINCT
           LTRIM(RTRIM(ISNULL(bbxmbm, ''))) AS bbxmbm,
           LTRIM(RTRIM(ISNULL(ybxmbm, ''))) AS ybxmbm,
           LTRIM(RTRIM(ISNULL(ybxmname, ''))) AS ybxmname,
           LTRIM(RTRIM(ISNULL(fylb, ''))) AS fylb,
           LTRIM(RTRIM(ISNULL(xmdj, ''))) AS xmdj
    FROM his_bbyyyb_xmdz
    WHERE ISNULL(LTRIM(RTRIM(bbxmbm)), '') <> '' AND ISNULL(LTRIM(RTRIM(ybxmbm)), '') <> '';
    """)).ToList();

var ybInserted = 0;
var seenYbKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
await using (var tx = await pgConn.BeginTransactionAsync())
{
    foreach (var y in legacyYb)
    {
        var localType = drugCodeToId.ContainsKey(y.bbxmbm) ? "DRUG" : "CHARGE_ITEM";
        var localCode = Truncate(y.bbxmbm, 64);
        var dedupKey = $"{localType}|{localCode}";
        if (!seenYbKeys.Add(dedupKey)) continue;

        var ybLevel = y.xmdj switch
        {
            "1" => "甲类",
            "2" => "乙类",
            "3" => "自费",
            _ => string.IsNullOrWhiteSpace(y.xmdj) ? null : Truncate(y.xmdj, 16)
        };

        await pgConn.ExecuteAsync("""
            INSERT INTO dict_yb_mapping
                (local_type, local_code, yb_code, yb_name, yb_level, self_pay_ratio, effective_from)
            VALUES
                (@LocalType, @LocalCode, @YbCode, @YbName, @YbLevel, 0, DATE '2026-01-01')
            ON CONFLICT (local_type, local_code, effective_from) DO UPDATE
            SET yb_code = EXCLUDED.yb_code, yb_name = EXCLUDED.yb_name, yb_level = EXCLUDED.yb_level;
            """, new
        {
            LocalType = localType,
            LocalCode = localCode,
            YbCode = Truncate(y.ybxmbm, 64),
            YbName = Truncate(string.IsNullOrWhiteSpace(y.ybxmname) ? y.ybxmbm : y.ybxmname, 200),
            YbLevel = ybLevel
        }, transaction: tx);
        ybInserted++;
    }
    await tx.CommitAsync();
}
Console.WriteLine($"  Source his_bbyyyb_xmdz distinct: {legacyYb.Count}, Upserted dict_yb_mapping: {ybInserted}");

// 6. 患者主索引迁移 (his_gh -> pat_patient，按身份证号去重合并，保留 blh)
Console.WriteLine("\n[Batch 6] Migrating Patient Master Index (his_gh -> pat_patient)...");
var legacyPatients = (await sqlConn.QueryAsync<LegacyPatientRow>("""
    SELECT LTRIM(RTRIM(ISNULL(blh, ''))) AS blh,
           LTRIM(RTRIM(ISNULL(xm, ''))) AS xm,
           LTRIM(RTRIM(ISNULL(srm, ''))) AS srm,
           LTRIM(RTRIM(ISNULL(xb, ''))) AS xb,
           csrq,
           LTRIM(RTRIM(ISNULL(sfz, ''))) AS sfz,
           LTRIM(RTRIM(ISNULL(lxdh, ''))) AS lxdh,
           LTRIM(RTRIM(ISNULL(dwdz, ''))) AS dwdz,
           LTRIM(RTRIM(ISNULL(psn_no, ''))) AS psn_no,
           ISNULL(iscyb, 0) AS iscyb
    FROM his_gh
    WHERE ISNULL(LTRIM(RTRIM(xm)), '') <> ''
    ORDER BY ghrq DESC;
    """)).ToList();

var seenIdCards = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var seenMrns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var patUpserted = 0;
var patSkippedDup = 0;
await using (var tx = await pgConn.BeginTransactionAsync())
{
    foreach (var p in legacyPatients)
    {
        var idCard = string.IsNullOrWhiteSpace(p.sfz) ? null : Truncate(p.sfz.ToUpperInvariant(), 32);
        var mrn = string.IsNullOrWhiteSpace(p.blh) ? null : Truncate(p.blh, 32);

        if (idCard is not null && !seenIdCards.Add(idCard))
        {
            patSkippedDup++;
            continue;
        }
        if (mrn is null)
        {
            mrn = idCard is not null ? $"ID{idCard[^Math.Min(12, idCard.Length)..]}" : $"HIS{patUpserted + 1:D7}";
        }
        if (!seenMrns.Add(mrn))
        {
            patSkippedDup++;
            continue;
        }

        var gender = p.xb.Contains("男") ? "M" : p.xb.Contains("女") ? "F" : "U";
        var feeType = p.iscyb || !string.IsNullOrWhiteSpace(p.psn_no) ? "YB_LOCAL" : "SELF_PAY";

        await pgConn.ExecuteAsync("""
            INSERT INTO pat_patient
                (mrn, name, pinyin_code, gender, birth_date, id_card_no, phone, address, default_fee_type, yb_psn_no)
            VALUES
                (@Mrn, @Name, @Pinyin, @Gender, @BirthDate, @IdCard, @Phone, @Address, @FeeType, @PsnNo)
            ON CONFLICT (mrn) DO NOTHING;
            """, new
        {
            Mrn = mrn,
            Name = Truncate(p.xm, 64),
            Pinyin = string.IsNullOrWhiteSpace(p.srm) ? null : Truncate(p.srm.ToUpperInvariant(), 64),
            Gender = gender,
            BirthDate = p.csrq.HasValue && p.csrq.Value.Year >= 1900 && p.csrq.Value.Year <= 2026 ? p.csrq.Value.Date : (DateTime?)null,
            IdCard = idCard,
            Phone = string.IsNullOrWhiteSpace(p.lxdh) ? null : Truncate(p.lxdh, 32),
            Address = string.IsNullOrWhiteSpace(p.dwdz) ? null : Truncate(p.dwdz, 256),
            FeeType = feeType,
            PsnNo = string.IsNullOrWhiteSpace(p.psn_no) ? null : Truncate(p.psn_no, 64)
        }, transaction: tx);
        patUpserted++;
    }
    await tx.CommitAsync();
}
Console.WriteLine($"  Source his_gh: {legacyPatients.Count}, Deduplicated patients inserted: {patUpserted}, Duplicates merged/skipped: {patSkippedDup}");

// 7. 药房期初库存试迁移 (his_yfstock sl > 0 -> inv_stock_batch + inv_stock_ledger)
Console.WriteLine("\n[Batch 7] Migrating initial pharmacy stock (his_yfstock -> inv_stock_batch)...");
var pharmacyDeptId = await pgConn.ExecuteScalarAsync<long>("SELECT id FROM sys_dept WHERE code = 'KS17' OR name LIKE '%西药房%' ORDER BY id LIMIT 1;");
var adminStaffId = await pgConn.ExecuteScalarAsync<long?>("SELECT id FROM sys_staff WHERE staff_no IN ('HIS0000','0001') ORDER BY id LIMIT 1;")
    ?? await pgConn.ExecuteScalarAsync<long>("SELECT id FROM sys_staff ORDER BY id LIMIT 1;");

var legacyStock = (await sqlConn.QueryAsync<LegacyStockRow>("""
    SELECT LTRIM(RTRIM(ISNULL(ypbm, ''))) AS ypbm,
           LTRIM(RTRIM(ISNULL(ph, ''))) AS ph,
           yxqz,
           ISNULL(zdj, 0) AS cost_price,
           SUM(ISNULL(sl, 0)) AS total_qty
    FROM his_yfstock
    WHERE ISNULL(sl, 0) > 0 AND ISNULL(LTRIM(RTRIM(ypbm)), '') <> ''
    GROUP BY LTRIM(RTRIM(ISNULL(ypbm, ''))), LTRIM(RTRIM(ISNULL(ph, ''))), yxqz, ISNULL(zdj, 0);
    """)).ToList();

var stockInserted = 0;
decimal totalStockQty = 0m;
await using (var tx = await pgConn.BeginTransactionAsync())
{
    foreach (var st in legacyStock)
    {
        if (!drugCodeToId.TryGetValue(st.ypbm, out var drugId)) continue;
        var batchNo = string.IsNullOrWhiteSpace(st.ph) ? "INIT-20261208" : Truncate(st.ph, 64);
        var expiry = st.yxqz.HasValue && st.yxqz.Value.Year >= 2020 && st.yxqz.Value.Year <= 2050
            ? st.yxqz.Value.Date
            : new DateTime(2028, 12, 31);
        var cost = st.cost_price >= 0 ? st.cost_price : 0m;

        var batchId = await pgConn.ExecuteScalarAsync<long?>("""
            INSERT INTO inv_stock_batch
                (warehouse_dept_id, item_type, item_id, batch_no, expiry_date, cost_price, qty_available, qty_reserved)
            VALUES
                (@DeptId, 'DRUG', @DrugId, @BatchNo, @Expiry, @Cost, @Qty, 0)
            ON CONFLICT (warehouse_dept_id, item_type, item_id, batch_no) DO NOTHING
            RETURNING id;
            """, new
        {
            DeptId = pharmacyDeptId,
            DrugId = drugId,
            BatchNo = batchNo,
            Expiry = expiry,
            Cost = cost,
            Qty = st.total_qty
        }, transaction: tx);

        if (batchId.HasValue)
        {
            await pgConn.ExecuteAsync("""
                INSERT INTO inv_stock_ledger
                    (batch_id, warehouse_dept_id, change_type, qty_delta, qty_after, ref_type, operated_by)
                VALUES
                    (@BatchId, @DeptId, 'INIT_STOCK', @Qty, @Qty, 'MIGRATION', @OpBy);
                """, new
            {
                BatchId = batchId.Value,
                DeptId = pharmacyDeptId,
                Qty = st.total_qty,
                OpBy = adminStaffId
            }, transaction: tx);
            stockInserted++;
            totalStockQty += st.total_qty;
        }
    }
    await tx.CommitAsync();
}
Console.WriteLine($"  Source his_yfstock (sl > 0 groups): {legacyStock.Count}, Inserted batches: {stockInserted}, Total qty: {totalStockQty:F2}");

Console.WriteLine("\n======================================================================");
Console.WriteLine(" Migration Reconciliation Completed Successfully!");
Console.WriteLine("======================================================================");

static string Truncate(string s, int maxLen) => s.Length <= maxLen ? s : s[..maxLen];

static (string DrugCategory, string MrFeeCategory) MapDrugCategory(int xmsfid, bool isAntibiotic) => xmsfid switch
{
    2 => ("PATENT_TCM", "PATENT_TCM"),
    3 or 23 => ("HERBAL", "HERBAL_MED"),
    _ => ("WESTERN", isAntibiotic ? "ANTIBIOTIC" : "WESTERN_MED")
};

static (string ItemCategory, string MrFeeCategory) MapChargeItemCategory(int xmsfid, bool isgh, bool iscw)
{
    if (isgh || xmsfid == 28) return ("REGISTRATION", "GENERAL_SERVICE");
    if (iscw || xmsfid is 27 or 31) return ("BED", "BED");
    return xmsfid switch
    {
        7 => ("LAB", "LAB_DIAG"),
        6 or 8 or 21 or 22 or 25 or 26 => ("EXAM", "IMAGING_DIAG"),
        18 => ("NURSING", "NURSING"),
        24 or 32 => ("MATERIAL", "MATERIAL"),
        29 => ("TREATMENT", "TCM_TREATMENT"),
        4 or 5 or 9 or 10 or 11 or 13 or 14 or 16 or 19 => ("TREATMENT", "GENERAL_TREATMENT"),
        _ => ("TREATMENT", "GENERAL_SERVICE")
    };
}

sealed class LegacyDeptRow { public int ksid { get; init; } public string ksname { get; init; } = ""; public bool ismz { get; init; } public bool isbq { get; init; } public bool isyj { get; init; } public bool isstop { get; init; } }
sealed class LegacyStaffRow { public int ryid { get; init; } public int? ksid { get; init; } public string ryname { get; init; } = ""; public string zh { get; init; } = ""; public bool isys { get; init; } public bool ishs { get; init; } }
sealed class LegacyDrugRow { public string YPBM { get; init; } = ""; public string YPNAME { get; init; } = ""; public string SRM { get; init; } = ""; public string ggname { get; init; } = ""; public string jxname { get; init; } = ""; public string ZDW { get; init; } = ""; public string XSDW { get; init; } = ""; public decimal BZL { get; init; } public decimal price { get; init; } public int xmsfid { get; init; } public bool iskss { get; init; } }
sealed class LegacyChargeItemRow { public string xmid { get; init; } = ""; public string xmbm { get; init; } = ""; public string xmname { get; init; } = ""; public string zjf { get; init; } = ""; public decimal price { get; init; } public int? ksid { get; init; } public int xmsfid { get; init; } public string dw { get; init; } = ""; public bool isyy { get; init; } public bool isgh { get; init; } public bool iscw { get; init; } }
sealed class LegacyYbRow { public string bbxmbm { get; init; } = ""; public string ybxmbm { get; init; } = ""; public string ybxmname { get; init; } = ""; public string fylb { get; init; } = ""; public string xmdj { get; init; } = ""; }
sealed class LegacyPatientRow { public string blh { get; init; } = ""; public string xm { get; init; } = ""; public string srm { get; init; } = ""; public string xb { get; init; } = ""; public DateTime? csrq { get; init; } public string sfz { get; init; } = ""; public string lxdh { get; init; } = ""; public string dwdz { get; init; } = ""; public string psn_no { get; init; } = ""; public bool iscyb { get; init; } }
sealed class LegacyStockRow { public string ypbm { get; init; } = ""; public string ph { get; init; } = ""; public DateTime? yxqz { get; init; } public decimal cost_price { get; init; } public decimal total_qty { get; init; } }
