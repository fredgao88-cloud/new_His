using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace NewHis.LegacyMigrator;

public static class LegacyStateRestorer
{
    public static async Task RunAsync(SqlConnection sqlConn, NpgsqlConnection pgConn)
    {
        Console.WriteLine("\n======================================================================");
        Console.WriteLine(" New HIS Full Legacy State Restoration (Mirroring Old HIS Live State)");
        Console.WriteLine("======================================================================");

        // Load lookup maps from PostgreSQL master data
        var deptsByName = (await pgConn.QueryAsync<(long id, string code, string name)>(
            "SELECT id, code, name FROM sys_dept;"))
            .GroupBy(x => x.name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().id, StringComparer.OrdinalIgnoreCase);

        var legacyDepts = (await sqlConn.QueryAsync<(int ksid, string ksname)>(
            "SELECT ksid, LTRIM(RTRIM(ISNULL(ksname,''))) AS ksname FROM his_ks WHERE ISNULL(LTRIM(RTRIM(ksname)),'') <> '';")).ToList();
        var legacyDeptIdToPgId = new Dictionary<int, long>();
        foreach (var d in legacyDepts)
        {
            if (deptsByName.TryGetValue(d.ksname, out var pid))
                legacyDeptIdToPgId[d.ksid] = pid;
        }
        var defaultDeptId = deptsByName.GetValueOrDefault("01中医科", deptsByName.Values.First());
        var tcmDeptId = deptsByName.GetValueOrDefault("01中医科", defaultDeptId);
        var giDeptId = deptsByName.GetValueOrDefault("消化内科", defaultDeptId);

        var staffList = (await pgConn.QueryAsync<(long id, string staff_no, string name, string staff_type)>(
            "SELECT id, staff_no, name, staff_type FROM sys_staff;")).ToList();
        var staffByName = staffList
            .GroupBy(x => x.name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().id, StringComparer.OrdinalIgnoreCase);
        var staffByLegacyId = new Dictionary<int, long>();
        foreach (var s in staffList)
        {
            if (s.staff_no.StartsWith("HIS") && int.TryParse(s.staff_no[3..], out var ryid))
                staffByLegacyId[ryid] = s.id;
        }
        var adminStaffId = staffList.FirstOrDefault(s => s.staff_no == "ADMIN001").id;
        if (adminStaffId == 0) adminStaffId = staffList.First().id;
        var defaultNurseId = staffList.FirstOrDefault(s => s.staff_type == "NURSE").id;
        if (defaultNurseId == 0) defaultNurseId = adminStaffId;
        var defaultDoctorId = staffList.FirstOrDefault(s => s.staff_type == "DOCTOR").id;
        if (defaultDoctorId == 0) defaultDoctorId = adminStaffId;

        long ResolveStaff(int? legacyId, string? name, long fallback)
        {
            if (legacyId.HasValue && staffByLegacyId.TryGetValue(legacyId.Value, out var id1)) return id1;
            if (!string.IsNullOrWhiteSpace(name) && staffByName.TryGetValue(name.Trim(), out var id2)) return id2;
            return fallback;
        }

        var drugsByCode = (await pgConn.QueryAsync<(long id, string code, string name, string unit, decimal price, string mr_cat)>(
            "SELECT id, drug_code, name, base_unit, retail_price, mr_fee_category FROM dict_drug;"))
            .GroupBy(x => x.code.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var chargeItemsByCode = (await pgConn.QueryAsync<(long id, string code, string name, string unit, decimal price, string mr_cat)>(
            "SELECT id, item_code, name, unit, unit_price, mr_fee_category FROM dict_charge_item;"))
            .GroupBy(x => x.code.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var defaultBedFeeItemId = chargeItemsByCode.Values.FirstOrDefault(x => x.mr_cat == "BED").id;

        // 0. Clear synthetic demo/test transactional data so the restored DB cleanly mirrors Old HIS
        Console.WriteLine("\n[Step 0] Clearing previous demo/benchmark transactional rows...");
        await pgConn.ExecuteAsync("""
            TRUNCATE TABLE
                ip_vital_signs,
                emr_document_version,
                emr_document,
                ext_lab_report,
                ext_exam_report,
                int_yb_compensation_task,
                int_yb_transaction_log,
                int_idempotency_key,
                fin_invoice,
                fin_payment,
                fin_deposit_ledger,
                fin_charge_item,
                inv_dispense_item,
                inv_dispense,
                fin_settlement,
                ip_order_execution,
                ip_order,
                ip_bed_transfer,
                ip_admission,
                ip_admission_notice,
                op_prescription_item,
                op_prescription,
                op_encounter,
                op_registration
            RESTART IDENTITY CASCADE;
            UPDATE sys_staff SET ward_id = NULL;
            DELETE FROM sys_bed;
            DELETE FROM sys_ward;
            """);
        Console.WriteLine("  Cleared transactional demo rows and reset wards/beds.");

        // 1. Restore Wards (his_bf -> sys_ward)
        Console.WriteLine("\n[Step 1] Restoring real wards (his_bf -> sys_ward)...");
        var legacyWards = (await sqlConn.QueryAsync<(int bfid, string bfname)>(
            "SELECT bfid, LTRIM(RTRIM(ISNULL(bfname,''))) AS bfname FROM his_bf ORDER BY bfid;")).ToList();

        var legacyWardIdToPgId = new Dictionary<int, long>();
        foreach (var w in legacyWards)
        {
            var code = $"BF{w.bfid:D2}";
            var deptId = w.bfid switch
            {
                3 => tcmDeptId,
                6 => giDeptId,
                _ => deptsByName.FirstOrDefault(kv => w.bfname.Contains(kv.Key) || kv.Key.Contains(w.bfname.Replace("病区", ""))).Value
            };
            if (deptId == 0) deptId = defaultDeptId;

            var wid = await pgConn.ExecuteScalarAsync<long>("""
                INSERT INTO sys_ward (code, name, dept_id, is_active)
                VALUES (@Code, @Name, @DeptId, TRUE)
                RETURNING id;
                """, new { Code = code, Name = w.bfname, DeptId = deptId });
            legacyWardIdToPgId[w.bfid] = wid;
        }
        var defaultWardId = legacyWardIdToPgId.GetValueOrDefault(3, legacyWardIdToPgId.Values.First());
        var giWardId = legacyWardIdToPgId.GetValueOrDefault(6, defaultWardId);

        // Re-link real hospital staff to real restored wards
        await pgConn.ExecuteAsync("UPDATE sys_staff SET ward_id = @W WHERE staff_no IN ('HIS100025','HIS100041','NURSE001','DOC001') OR dept_id = @TcmDept;", new { W = defaultWardId, TcmDept = tcmDeptId });
        await pgConn.ExecuteAsync("UPDATE sys_staff SET ward_id = @W WHERE staff_no IN ('HIS100050','DOC002') OR dept_id = @GiDept;", new { W = giWardId, GiDept = giDeptId });
        Console.WriteLine($"  Restored {legacyWardIdToPgId.Count} real wards.");

        // 2. Restore Beds (his_bc -> sys_bed)
        Console.WriteLine("\n[Step 2] Restoring all real beds (his_bc -> sys_bed)...");
        var legacyBeds = (await sqlConn.QueryAsync<LegacyBedRow>("""
            SELECT bcid, bfid, LTRIM(RTRIM(ISNULL(bch,''))) AS bch, LTRIM(RTRIM(ISNULL(bcname,''))) AS bcname,
                   ISNULL(money, 0) AS money, ISNULL(issy, 0) AS issy
            FROM his_bc
            ORDER BY bfid, bcid;
            """)).ToList();

        var legacyBedIdToPgId = new Dictionary<int, long>();
        var bedIdToWardPgId = new Dictionary<long, long>();
        var usedBedNos = new HashSet<(long wardId, string bedNo)>();
        foreach (var b in legacyBeds)
        {
            if (!legacyWardIdToPgId.TryGetValue(b.bfid, out var pgWardId))
                pgWardId = defaultWardId;

            var rawBedNo = !string.IsNullOrWhiteSpace(b.bcname) ? b.bcname : (!string.IsNullOrWhiteSpace(b.bch) ? b.bch : $"{b.bcid}床");
            var bedNo = Truncate(rawBedNo, 30);
            if (!usedBedNos.Add((pgWardId, bedNo)))
            {
                bedNo = Truncate($"{bedNo}({b.bcid})", 32);
                usedBedNos.Add((pgWardId, bedNo));
            }

            var pgBedId = await pgConn.ExecuteScalarAsync<long>("""
                INSERT INTO sys_bed (ward_id, bed_no, bed_status, daily_fee_item_id, is_active)
                VALUES (@WardId, @BedNo, 'VACANT', @FeeItemId, TRUE)
                RETURNING id;
                """, new { WardId = pgWardId, BedNo = bedNo, FeeItemId = defaultBedFeeItemId > 0 ? (long?)defaultBedFeeItemId : null });
            legacyBedIdToPgId[b.bcid] = pgBedId;
            bedIdToWardPgId[pgBedId] = pgWardId;
        }
        Console.WriteLine($"  Restored {legacyBedIdToPgId.Count} real beds across {legacyWardIdToPgId.Count} wards.");

        // 3. Build Patient Lookup (pat_patient) & Ensure Missing Patients Exist
        Console.WriteLine("\n[Step 3] Indexing patients and resolving legacy patient links...");
        var patRows = (await pgConn.QueryAsync<(long id, string mrn, string name, string? id_card_no)>(
            "SELECT id, mrn, name, id_card_no FROM pat_patient;")).ToList();
        var patByMrn = patRows.GroupBy(x => x.mrn.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().id, StringComparer.OrdinalIgnoreCase);
        var patByIdCard = patRows.Where(x => !string.IsNullOrWhiteSpace(x.id_card_no))
            .GroupBy(x => x.id_card_no!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().id, StringComparer.OrdinalIgnoreCase);
        var patByName = patRows.GroupBy(x => x.name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().id, StringComparer.OrdinalIgnoreCase);

        async Task<long> ResolveOrCreatePatientAsync(LegacyGhRow g)
        {
            var blh = g.blh.Trim();
            var sfz = g.sfz.Trim();
            var xm = string.IsNullOrWhiteSpace(g.xm) ? $"患者{g.lsh}" : g.xm.Trim();

            if (!string.IsNullOrEmpty(blh) && patByMrn.TryGetValue(blh, out var id1)) return id1;
            if (!string.IsNullOrEmpty(sfz) && patByIdCard.TryGetValue(sfz, out var id2)) return id2;
            if (patByName.TryGetValue(xm, out var id3)) return id3;

            var mrn = !string.IsNullOrEmpty(blh) ? Truncate(blh, 32) : Truncate($"L{g.lsh}", 32);
            if (patByMrn.ContainsKey(mrn)) mrn = Truncate($"{mrn}_{g.lsh[^Math.Min(4, g.lsh.Length)..]}", 32);
            string? idCard = !string.IsNullOrEmpty(sfz) && !patByIdCard.ContainsKey(sfz) ? Truncate(sfz, 32) : null;
            var gender = g.xb.Contains('男') ? "M" : g.xb.Contains('女') ? "F" : "U";
            var feeType = !string.IsNullOrWhiteSpace(g.psn_no) ? "YB_LOCAL" : "SELF_PAY";

            var newId = await pgConn.ExecuteScalarAsync<long>("""
                INSERT INTO pat_patient (mrn, name, gender, birth_date, id_card_no, phone, address, default_fee_type, yb_psn_no)
                VALUES (@Mrn, @Name, @Gender, @BirthDate, @IdCard, @Phone, @Address, @FeeType, @PsnNo)
                ON CONFLICT (mrn) DO UPDATE SET updated_at = NOW()
                RETURNING id;
                """, new
            {
                Mrn = mrn,
                Name = Truncate(xm, 64),
                Gender = gender,
                BirthDate = g.csrq?.Date,
                IdCard = idCard,
                Phone = string.IsNullOrWhiteSpace(g.lxdh) ? null : Truncate(g.lxdh.Trim(), 32),
                Address = string.IsNullOrWhiteSpace(g.dwdz) ? null : Truncate(g.dwdz.Trim(), 256),
                FeeType = feeType,
                PsnNo = string.IsNullOrWhiteSpace(g.psn_no) ? null : Truncate(g.psn_no.Trim(), 64)
            });

            patByMrn[mrn] = newId;
            if (idCard is not null) patByIdCard[idCard] = newId;
            patByName[xm] = newId;
            return newId;
        }

        // 4. Restore ALL Inpatient Admissions (his_gh zymzid=2 -> ip_admission)
        Console.WriteLine("\n[Step 4] Restoring ALL real inpatient admissions (27 active IN_WARD + historical DISCHARGED)...");
        var legacyAdmissions = (await sqlConn.QueryAsync<LegacyGhRow>("""
            SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh,
                   LTRIM(RTRIM(ISNULL(blh,''))) AS blh,
                   LTRIM(RTRIM(ISNULL(xm,''))) AS xm,
                   LTRIM(RTRIM(ISNULL(xb,''))) AS xb,
                   csrq,
                   LTRIM(RTRIM(ISNULL(sfz,''))) AS sfz,
                   LTRIM(RTRIM(ISNULL(lxdh,''))) AS lxdh,
                   LTRIM(RTRIM(ISNULL(dwdz,''))) AS dwdz,
                   LTRIM(RTRIM(ISNULL(psn_no,''))) AS psn_no,
                   LTRIM(RTRIM(ISNULL(hi_type,''))) AS hi_type,
                   LTRIM(RTRIM(ISNULL(insuplc_admdvs,''))) AS insuplc_admdvs,
                   ksid, LTRIM(RTRIM(ISNULL(ksname,''))) AS ksname,
                   bfid, cwid, LTRIM(RTRIM(ISNULL(cwhname,''))) AS cwhname,
                   ysid, LTRIM(RTRIM(ISNULL(ysname,''))) AS ysname,
                   ghrq, fpcwrq, cyrq,
                   ISNULL(iscyb, 0) AS iscyb,
                   ISNULL(yjjmoney, 0) AS yjjmoney,
                   ISNULL(fymoney, 0) AS fymoney,
                   LTRIM(RTRIM(ISNULL(lczd, ISNULL(jbname, '待查')))) AS lczd,
                   LTRIM(RTRIM(ISNULL(jbbm,''))) AS jbbm
            FROM his_gh
            WHERE zymzid = 2 AND ISNULL(istf, 0) = 0 AND ISNULL(LTRIM(RTRIM(lsh)),'') <> ''
            ORDER BY ISNULL(iscyb, 0) ASC, ghrq DESC;
            """)).ToList();

        var admLshToPgId = new Dictionary<string, (long admId, long patientId, DateTime admitAt, bool isActive)>(StringComparer.OrdinalIgnoreCase);
        var activeOccupiedBedIds = new HashSet<long>();
        var activeCount = 0;
        var dischargedCount = 0;
        var bedCollisionResolved = 0;

        await using (var tx = await pgConn.BeginTransactionAsync())
        {
            foreach (var g in legacyAdmissions)
            {
                var patientId = await ResolveOrCreatePatientAsync(g);
                var deptId = (g.ksid.HasValue && legacyDeptIdToPgId.TryGetValue(g.ksid.Value, out var dId))
                    ? dId
                    : (deptsByName.TryGetValue(g.ksname, out var dId2) ? dId2 : defaultDeptId);
                var wardId = (g.bfid.HasValue && legacyWardIdToPgId.TryGetValue(g.bfid.Value, out var wId))
                    ? wId
                    : (deptId == giDeptId ? giWardId : defaultWardId);
                long? bedId = (g.cwid.HasValue && legacyBedIdToPgId.TryGetValue(g.cwid.Value, out var bId)) ? bId : null;
                var doctorId = ResolveStaff(g.ysid, g.ysname, defaultDoctorId);
                var isActive = !g.iscyb;
                var status = isActive ? "IN_WARD" : "DISCHARGED";
                var admitAt = g.ghrq ?? DateTime.Now;
                var diag = string.IsNullOrWhiteSpace(g.lczd) ? "待查" : Truncate(g.lczd, 200);
                var feeType = !string.IsNullOrWhiteSpace(g.psn_no) ? "YB_LOCAL" : "SELF_PAY";

                if (isActive)
                {
                    if (!bedId.HasValue || activeOccupiedBedIds.Contains(bedId.Value))
                    {
                        // Resolve legacy bed collision by picking a vacant bed in the same ward
                        var fallbackBed = bedIdToWardPgId.FirstOrDefault(kv => kv.Value == wardId && !activeOccupiedBedIds.Contains(kv.Key)).Key;
                        if (fallbackBed > 0)
                        {
                            bedId = fallbackBed;
                            bedCollisionResolved++;
                        }
                        else
                        {
                            bedId = null;
                        }
                    }
                    if (bedId.HasValue) activeOccupiedBedIds.Add(bedId.Value);
                }

                var admId = await pgConn.ExecuteScalarAsync<long>("""
                    INSERT INTO ip_admission
                        (adm_no, patient_id, dept_id, ward_id, bed_id, attending_doctor_id,
                         fee_type, yb_med_type, yb_insutype, yb_insuplc_admdvs,
                         admit_diag_name, status, admitted_at, entered_ward_at, entered_ward_by, discharged_at, created_by)
                    VALUES
                        (@AdmNo, @PatientId, @DeptId, @WardId, @BedId, @DoctorId,
                         @FeeType, @YbMedType, @YbInsutype, @YbAdmdvs,
                         @Diag, @Status, @AdmittedAt, @EnteredAt, @EnteredBy, @DischargedAt, @CreatedBy)
                    RETURNING id;
                    """, new
                {
                    AdmNo = Truncate(g.lsh, 32),
                    PatientId = patientId,
                    DeptId = deptId,
                    WardId = wardId,
                    BedId = bedId,
                    DoctorId = doctorId,
                    FeeType = feeType,
                    YbMedType = feeType == "YB_LOCAL" ? "21" : null,
                    YbInsutype = string.IsNullOrWhiteSpace(g.hi_type) ? null : Truncate(g.hi_type, 16),
                    YbAdmdvs = string.IsNullOrWhiteSpace(g.insuplc_admdvs) ? null : Truncate(g.insuplc_admdvs, 16),
                    Diag = diag,
                    Status = status,
                    AdmittedAt = admitAt,
                    EnteredAt = g.fpcwrq ?? admitAt,
                    EnteredBy = defaultNurseId,
                    DischargedAt = isActive ? null : (DateTime?)(g.cyrq ?? admitAt),
                    CreatedBy = adminStaffId
                }, transaction: tx);

                admLshToPgId[g.lsh] = (admId, patientId, admitAt, isActive);

                if (isActive)
                {
                    activeCount++;
                    if (bedId.HasValue)
                    {
                        await pgConn.ExecuteAsync("""
                            UPDATE sys_bed SET bed_status = 'OCCUPIED', current_adm_id = @AdmId WHERE id = @BedId;
                            INSERT INTO ip_bed_transfer (admission_id, to_dept_id, to_ward_id, to_bed_id, transfer_type, effective_at, operated_by)
                            VALUES (@AdmId, @DeptId, @WardId, @BedId, 'ENTER_WARD', @EnteredAt, @OpBy);
                            """, new { AdmId = admId, BedId = bedId.Value, DeptId = deptId, WardId = wardId, EnteredAt = g.fpcwrq ?? admitAt, OpBy = defaultNurseId }, transaction: tx);
                    }
                }
                else
                {
                    dischargedCount++;
                }
            }
            await tx.CommitAsync();
        }
        Console.WriteLine($"  Restored {admLshToPgId.Count} admissions: {activeCount} IN_WARD (beds occupied: {activeOccupiedBedIds.Count}, collisions resolved: {bedCollisionResolved}), {dischargedCount} DISCHARGED.");

        // Pick detail scope: ALL 27 active inpatients + 40 most recent discharged inpatients
        var detailLshSet = admLshToPgId.Where(kv => kv.Value.isActive).Select(kv => kv.Key)
            .Concat(admLshToPgId.Where(kv => !kv.Value.isActive).OrderByDescending(kv => kv.Value.admitAt).Take(40).Select(kv => kv.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 5. Restore Inpatient Deposits (his_yjjmoney -> fin_deposit_ledger)
        Console.WriteLine("\n[Step 5] Restoring inpatient deposits (his_yjjmoney -> fin_deposit_ledger)...");
        var legacyDeposits = (await sqlConn.QueryAsync<LegacyDepositRow>("""
            SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh,
                   LTRIM(RTRIM(ISNULL(id,''))) AS id,
                   ISNULL(amoney, 0) AS amoney,
                   czryid, jqrq, ISNULL(istf, 0) AS istf, ISNULL(zffsid, 1) AS zffsid
            FROM his_yjjmoney
            WHERE ISNULL(LTRIM(RTRIM(lsh)),'') <> ''
            ORDER BY lsh, jqrq, id;
            """)).ToList();

        var runningBalance = new Dictionary<long, decimal>();
        var depositCount = 0;
        var receiptSeq = 1;
        await using (var tx = await pgConn.BeginTransactionAsync())
        {
            foreach (var dep in legacyDeposits)
            {
                if (!admLshToPgId.TryGetValue(dep.lsh, out var adm)) continue;
                var amt = dep.istf ? -Math.Abs(dep.amoney) : dep.amoney;
                var transType = dep.istf ? "REFUND" : "DEPOSIT";
                var payMethod = dep.zffsid switch { 2 => "WECHAT", 3 => "ALIPAY", 4 => "POS", _ => "CASH" };
                var bal = runningBalance.GetValueOrDefault(adm.admId) + amt;
                runningBalance[adm.admId] = bal;

                var receiptNo = Truncate($"YJJ{(string.IsNullOrWhiteSpace(dep.id) ? receiptSeq.ToString("D6") : dep.id)}_{receiptSeq}", 32);
                receiptSeq++;

                await pgConn.ExecuteAsync("""
                    INSERT INTO fin_deposit_ledger
                        (admission_id, patient_id, trans_type, pay_method, amount, balance_after, receipt_no, operated_by, operated_at)
                    VALUES
                        (@AdmId, @PatientId, @TransType, @PayMethod, @Amount, @Balance, @ReceiptNo, @OpBy, @OpAt);
                    """, new
                {
                    AdmId = adm.admId,
                    PatientId = adm.patientId,
                    TransType = transType,
                    PayMethod = payMethod,
                    Amount = amt,
                    Balance = bal,
                    ReceiptNo = receiptNo,
                    OpBy = ResolveStaff(dep.czryid, null, adminStaffId),
                    OpAt = dep.jqrq ?? adm.admitAt
                }, transaction: tx);
                depositCount++;
            }
            await tx.CommitAsync();
        }
        Console.WriteLine($"  Restored {depositCount} deposit ledger rows.");

        // 6. Restore Inpatient Orders (his_bl_yzzycf -> ip_order & ip_order_execution)
        Console.WriteLine("\n[Step 6] Restoring real inpatient orders (all 27 active + 40 recent discharged)...");
        var legacyOrders = (await sqlConn.QueryAsync<LegacyOrderRow>("""
            SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh,
                   ISNULL(yzlxid, 1) AS yzlxid,
                   LTRIM(RTRIM(ISNULL(yzlxname,''))) AS yzlxname,
                   LTRIM(RTRIM(ISNULL(zsnew,''))) AS zsnew,
                   LTRIM(RTRIM(ISNULL(zsbj,''))) AS zsbj,
                   LTRIM(RTRIM(ISNULL(ypbm,''))) AS ypbm,
                   LTRIM(RTRIM(ISNULL(ypname,''))) AS ypname,
                   LTRIM(RTRIM(ISNULL(yztext,''))) AS yztext,
                   LTRIM(RTRIM(ISNULL(bcyl,''))) AS bcyl,
                   LTRIM(RTRIM(ISNULL(yldw,''))) AS yldw,
                   LTRIM(RTRIM(ISNULL(pc,''))) AS pc,
                   LTRIM(RTRIM(ISNULL(ypyf,''))) AS ypyf,
                   ISNULL(sl, 1) AS sl,
                   ISNULL(zxdj, 0) AS zxdj,
                   ISNULL(amoney, 0) AS amoney,
                   szsj, hsshrq, endysrq, endhsrq,
                   ISNULL(issh, 0) AS issh,
                   ISNULL(iszx, 0) AS iszx,
                   ISNULL(isend, 0) AS isend,
                   ISNULL(iszf, 0) AS iszf,
                   cfysid, LTRIM(RTRIM(ISNULL(ysname, ISNULL(cfysname,'')))) AS ysname,
                   hsshczryid, LTRIM(RTRIM(ISNULL(hsshczryname,''))) AS hsshczryname,
                   endysid, endhsshczryid,
                   LTRIM(RTRIM(ISNULL(xsdwname,''))) AS xsdwname
            FROM his_bl_yzzycf
            WHERE lsh IN (
                SELECT lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 0
                UNION
                SELECT TOP 40 lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 1 ORDER BY ghrq DESC
            )
            ORDER BY lsh, szsj, sortno;
            """)).ToList();

        var groupMap = new Dictionary<(long admId, string key), int>();
        var nextGroupNo = 100100;
        var orderCount = 0;
        var execCount = 0;
        var orderSeq = 1;

        await using (var tx = await pgConn.BeginTransactionAsync())
        {
            foreach (var o in legacyOrders)
            {
                if (!admLshToPgId.TryGetValue(o.lsh, out var adm)) continue;

                var orderType = o.yzlxid == 2 ? "LONG_TERM" : "STAT";
                var isTextNote = o.ypbm == "11111" || o.yzlxname.Contains("自已填写") || o.yzlxname.Contains("自己填写") || string.IsNullOrWhiteSpace(o.ypbm);
                string itemType;
                long? itemId = null;
                string? itemCode = null;
                string? unit = null;
                decimal unitPrice = o.zxdj;
                var itemName = !string.IsNullOrWhiteSpace(o.yztext) ? o.yztext : (!string.IsNullOrWhiteSpace(o.ypname) ? o.ypname : "医嘱项");

                if (isTextNote)
                {
                    itemType = "TEXT_NOTE";
                }
                else if (drugsByCode.TryGetValue(o.ypbm, out var drug))
                {
                    itemType = "DRUG";
                    itemId = drug.id;
                    itemCode = drug.code;
                    unit = !string.IsNullOrWhiteSpace(o.xsdwname) ? Truncate(o.xsdwname, 16) : drug.unit;
                    if (unitPrice <= 0) unitPrice = drug.price;
                    if (string.IsNullOrWhiteSpace(itemName) || itemName == "自已填写") itemName = drug.name;
                }
                else if (chargeItemsByCode.TryGetValue(o.ypbm, out var ci))
                {
                    itemType = o.yzlxname.Contains("检验") ? "LAB" : o.yzlxname.Contains("检查") ? "EXAM" : "TREATMENT";
                    itemId = ci.id;
                    itemCode = ci.code;
                    unit = !string.IsNullOrWhiteSpace(o.yldw) ? Truncate(o.yldw, 16) : ci.unit;
                    if (unitPrice <= 0) unitPrice = ci.price;
                }
                else
                {
                    itemType = "TREATMENT";
                    itemCode = Truncate(o.ypbm, 64);
                    unit = !string.IsNullOrWhiteSpace(o.yldw) ? Truncate(o.yldw, 16) : (!string.IsNullOrWhiteSpace(o.xsdwname) ? Truncate(o.xsdwname, 16) : "次");
                }

                int? groupNo = null;
                var grpKey = !string.IsNullOrWhiteSpace(o.zsnew) ? o.zsnew : o.zsbj;
                if (!string.IsNullOrWhiteSpace(grpKey) && grpKey != "0")
                {
                    if (!groupMap.TryGetValue((adm.admId, grpKey), out var gno))
                    {
                        gno = nextGroupNo++;
                        groupMap[(adm.admId, grpKey)] = gno;
                    }
                    groupNo = gno;
                }

                var status = o.iszf ? "VOIDED"
                    : o.isend ? "STOPPED"
                    : o.iszx ? (orderType == "LONG_TERM" ? "EXECUTING" : "EXECUTED")
                    : o.issh ? "VERIFIED"
                    : "SUBMITTED";

                var orderedAt = o.szsj ?? adm.admitAt;
                var orderedBy = ResolveStaff(o.cfysid, o.ysname, defaultDoctorId);
                var verifiedBy = o.issh ? (long?)ResolveStaff(o.hsshczryid, o.hsshczryname, defaultNurseId) : null;
                var qty = o.sl > 0 ? o.sl : 1m;
                var dosage = string.IsNullOrWhiteSpace(o.bcyl) ? null : Truncate($"{o.bcyl}{o.yldw}", 64);
                var orderNo = $"LYZ{orderSeq++:D7}";

                var orderId = await pgConn.ExecuteScalarAsync<long>("""
                    INSERT INTO ip_order
                        (order_no, admission_id, patient_id, group_no, order_type, item_type,
                         item_id, item_code, item_name, dosage, frequency, route, quantity, unit, unit_price,
                         status, ordered_by, ordered_at, verified_by, verified_at,
                         stopped_by, stopped_at, stop_verified_by, stop_verified_at)
                    VALUES
                        (@OrderNo, @AdmId, @PatientId, @GroupNo, @OrderType, @ItemType,
                         @ItemId, @ItemCode, @ItemName, @Dosage, @Freq, @Route, @Qty, @Unit, @Price,
                         @Status, @OrderedBy, @OrderedAt, @VerifiedBy, @VerifiedAt,
                         @StoppedBy, @StoppedAt, @StopVerifiedBy, @StopVerifiedAt)
                    RETURNING id;
                    """, new
                {
                    OrderNo = orderNo,
                    AdmId = adm.admId,
                    PatientId = adm.patientId,
                    GroupNo = groupNo,
                    OrderType = orderType,
                    ItemType = itemType,
                    ItemId = itemId,
                    ItemCode = itemCode,
                    ItemName = Truncate(itemName, 200),
                    Dosage = dosage,
                    Freq = string.IsNullOrWhiteSpace(o.pc) ? null : Truncate(o.pc, 32),
                    Route = string.IsNullOrWhiteSpace(o.ypyf) ? null : Truncate(o.ypyf, 32),
                    Qty = qty,
                    Unit = unit,
                    Price = unitPrice >= 0 ? unitPrice : 0m,
                    Status = status,
                    OrderedBy = orderedBy,
                    OrderedAt = orderedAt,
                    VerifiedBy = verifiedBy,
                    VerifiedAt = o.issh ? (o.hsshrq ?? orderedAt) : (DateTime?)null,
                    StoppedBy = o.isend ? (long?)ResolveStaff(o.endysid, null, orderedBy) : null,
                    StoppedAt = o.isend ? (o.endysrq ?? o.endhsrq ?? orderedAt) : (DateTime?)null,
                    StopVerifiedBy = o.isend ? (long?)ResolveStaff(o.endhsshczryid, null, defaultNurseId) : null,
                    StopVerifiedAt = o.isend ? (o.endhsrq ?? o.endysrq ?? orderedAt) : (DateTime?)null
                }, transaction: tx);
                orderCount++;

                if (o.iszx && !o.iszf)
                {
                    var execDate = (o.hsshrq ?? orderedAt).Date;
                    await pgConn.ExecuteAsync("""
                        INSERT INTO ip_order_execution
                            (order_id, admission_id, group_no, exec_date, exec_seq, exec_status, exec_qty, exec_amount, executed_by, executed_at)
                        VALUES
                            (@OrderId, @AdmId, @GroupNo, @ExecDate, 1, 'EXECUTED', @Qty, @Amt, @ExecBy, @ExecAt)
                        ON CONFLICT DO NOTHING;
                        """, new
                    {
                        OrderId = orderId,
                        AdmId = adm.admId,
                        GroupNo = groupNo,
                        ExecDate = execDate,
                        Qty = qty,
                        Amt = o.amoney != 0 ? Math.Round(o.amoney, 2) : Math.Round(qty * unitPrice, 2),
                        ExecBy = verifiedBy ?? defaultNurseId,
                        ExecAt = o.hsshrq ?? orderedAt
                    }, transaction: tx);
                    execCount++;
                }
            }
            await pgConn.ExecuteAsync($"SELECT setval('ip_order_group_seq', {Math.Max(nextGroupNo + 10, 100100)});", transaction: tx);
            await tx.CommitAsync();
        }
        Console.WriteLine($"  Restored {orderCount} inpatient orders and {execCount} order execution records.");

        // 7. Restore Inpatient Charges (his_zycf + his_zycz -> fin_charge_item) for the detail cohort
        Console.WriteLine("\n[Step 7] Restoring real inpatient charges (his_zycf + his_zycz -> fin_charge_item)...");
        var ipDrugCharges = (await sqlConn.QueryAsync<LegacyIpChargeRow>("""
            SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh,
                   LTRIM(RTRIM(ISNULL(ypbm,''))) AS code,
                   LTRIM(RTRIM(ISNULL(ypname,''))) AS name,
                   ISNULL(sl, 1) AS qty,
                   ISNULL(xj, ISNULL(zj, 0)) AS unit_price,
                   ISNULL(ssmoney, ISNULL(amoney, 0)) AS amount,
                   ISNULL(xmsflxid, 1) AS xmsflxid,
                   ckrq AS charge_dt,
                   CAST(NULL AS INT) AS ysid
            FROM his_zycf
            WHERE lsh IN (
                SELECT lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 0
                UNION
                SELECT TOP 20 lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 1 ORDER BY ghrq DESC
            );
            """)).ToList();

        var ipSvcCharges = (await sqlConn.QueryAsync<LegacyIpChargeRow>("""
            SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh,
                   LTRIM(RTRIM(ISNULL(xmbm, CAST(xmid AS VARCHAR(32))))) AS code,
                   LTRIM(RTRIM(ISNULL(xmname,''))) AS name,
                   ISNULL(sl, 1) AS qty,
                   ISNULL(dj, ISNULL(sfdj, 0)) AS unit_price,
                   ISNULL(ssmoney, ISNULL(money, 0)) AS amount,
                   ISNULL(xmsflxid, 9) AS xmsflxid,
                   ckrq AS charge_dt,
                   ysid
            FROM his_zycz
            WHERE lsh IN (
                SELECT lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 0
                UNION
                SELECT TOP 20 lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 1 ORDER BY ghrq DESC
            );
            """)).ToList();

        var chargeCount = 0;
        long srcSeq = 1;
        await using (var tx = await pgConn.BeginTransactionAsync())
        {
            foreach (var c in ipDrugCharges.Concat(ipSvcCharges))
            {
                if (!admLshToPgId.TryGetValue(c.lsh, out var adm)) continue;
                var mrCat = MapMrFeeCategory(c.xmsflxid);
                var dt = c.charge_dt ?? adm.admitAt;
                await pgConn.ExecuteAsync("""
                    INSERT INTO fin_charge_item
                        (scene, patient_id, admission_id, source_type, source_id, charge_date,
                         item_code, item_name, mr_fee_category, quantity, refunded_qty, unit_price, amount, billed_by, billed_at)
                    VALUES
                        ('INPATIENT', @PatientId, @AdmId, 'MANUAL', @SrcId, @ChargeDate,
                         @Code, @Name, @MrCat, @Qty, 0, @Price, @Amount, @BilledBy, @BilledAt);
                    """, new
                {
                    PatientId = adm.patientId,
                    AdmId = adm.admId,
                    SrcId = srcSeq++,
                    ChargeDate = dt.Date,
                    Code = Truncate(string.IsNullOrWhiteSpace(c.code) ? "LEGACY" : c.code, 64),
                    Name = Truncate(string.IsNullOrWhiteSpace(c.name) ? "住院费用" : c.name, 200),
                    MrCat = mrCat,
                    Qty = c.qty,
                    Price = c.unit_price,
                    Amount = Math.Round(c.amount, 2),
                    BilledBy = ResolveStaff(c.ysid, null, defaultNurseId),
                    BilledAt = dt
                }, transaction: tx);
                chargeCount++;
            }
            await tx.CommitAsync();
        }
        Console.WriteLine($"  Restored {chargeCount} real inpatient charge items (drugs: {ipDrugCharges.Count}, services: {ipSvcCharges.Count}).");

        // 8. Restore Inpatient Settlements (his_zyjz -> fin_settlement + fin_payment)
        Console.WriteLine("\n[Step 8] Restoring inpatient discharge settlements (his_zyjz -> fin_settlement)...");
        var legacyIpSettles = (await sqlConn.QueryAsync<LegacyIpSettleRow>("""
            SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh,
                   LTRIM(RTRIM(ISNULL(id,''))) AS id,
                   jzrq, czryid,
                   ISNULL(amoney, 0) AS amoney,
                   ISNULL(ybtcje, ISNULL(ybmoney, 0)) AS yb_fund,
                   ISNULL(grzhzf, 0) AS yb_acct,
                   ISNULL(grzfje, ISNULL(xjmoney, 0)) AS self_pay,
                   LTRIM(RTRIM(ISNULL(mdtrt_id,''))) AS mdtrt_id,
                   LTRIM(RTRIM(ISNULL(selt_id,''))) AS selt_id
            FROM his_zyjz
            WHERE ISNULL(isjz, 0) = 1 AND ISNULL(iszf, 0) = 0 AND ISNULL(LTRIM(RTRIM(lsh)),'') <> ''
            ORDER BY jzrq DESC;
            """)).ToList();

        var ipSettleCount = 0;
        var settleSeq = 1;
        await using (var tx = await pgConn.BeginTransactionAsync())
        {
            foreach (var s in legacyIpSettles)
            {
                if (!admLshToPgId.TryGetValue(s.lsh, out var adm)) continue;
                var total = Math.Round(s.amoney, 2);
                var ybFund = Math.Round(s.yb_fund, 2);
                var ybAcct = Math.Round(s.yb_acct, 2);
                var selfPay = Math.Round(total - ybFund - ybAcct, 2);
                var feeType = (ybFund > 0 || ybAcct > 0 || !string.IsNullOrWhiteSpace(s.selt_id)) ? "YB_LOCAL" : "SELF_PAY";
                var settleNo = Truncate($"ZYJS{s.lsh}_{settleSeq++}", 32);
                var dt = s.jzrq ?? adm.admitAt;

                var sid = await pgConn.ExecuteScalarAsync<long>("""
                    INSERT INTO fin_settlement
                        (settle_no, settle_type, scene, patient_id, admission_id, fee_type,
                         total_amount, yb_fund_pay, yb_acct_pay, self_pay, status,
                         yb_mdtrt_id, yb_setl_id, yb_setl_time, yb_acct_date, settled_by, settled_at)
                    VALUES
                        (@SettleNo, 'CHARGE', 'INPATIENT', @PatientId, @AdmId, @FeeType,
                         @Total, @YbFund, @YbAcct, @SelfPay, 'SETTLED',
                         @MdtrtId, @SetlId, @SetlTime, @AcctDate, @SettledBy, @SettledAt)
                    RETURNING id;
                    """, new
                {
                    SettleNo = settleNo,
                    PatientId = adm.patientId,
                    AdmId = adm.admId,
                    FeeType = feeType,
                    Total = total,
                    YbFund = ybFund,
                    YbAcct = ybAcct,
                    SelfPay = selfPay,
                    MdtrtId = string.IsNullOrWhiteSpace(s.mdtrt_id) ? null : Truncate(s.mdtrt_id, 64),
                    SetlId = string.IsNullOrWhiteSpace(s.selt_id) ? null : Truncate(s.selt_id, 64),
                    SetlTime = string.IsNullOrWhiteSpace(s.selt_id) ? (DateTime?)null : dt,
                    AcctDate = string.IsNullOrWhiteSpace(s.selt_id) ? (DateTime?)null : dt.Date,
                    SettledBy = ResolveStaff(s.czryid, null, adminStaffId),
                    SettledAt = dt
                }, transaction: tx);

                if (ybFund > 0)
                    await pgConn.ExecuteAsync("INSERT INTO fin_payment (settlement_id, pay_method, amount, paid_at) VALUES (@S, 'YB_FUND', @A, @D);", new { S = sid, A = ybFund, D = dt }, transaction: tx);
                if (ybAcct > 0)
                    await pgConn.ExecuteAsync("INSERT INTO fin_payment (settlement_id, pay_method, amount, paid_at) VALUES (@S, 'YB_ACCT', @A, @D);", new { S = sid, A = ybAcct, D = dt }, transaction: tx);
                if (selfPay != 0)
                    await pgConn.ExecuteAsync("INSERT INTO fin_payment (settlement_id, pay_method, amount, paid_at) VALUES (@S, 'CASH', @A, @D);", new { S = sid, A = selfPay, D = dt }, transaction: tx);

                ipSettleCount++;
            }
            await tx.CommitAsync();
        }
        Console.WriteLine($"  Restored {ipSettleCount} inpatient discharge settlements.");

        // 9. Restore Vital Signs (his_bl_twb -> ip_vital_signs)
        Console.WriteLine("\n[Step 9] Restoring real vital signs curves (his_bl_twb -> ip_vital_signs)...");
        var legacyVitals = (await sqlConn.QueryAsync<LegacyVitalRow>("""
            SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh, rq, zyts,
                   tw2, tw6, tw10, tw14, tw18, tw22,
                   mb2, mb6, mb10, mb14, mb18, mb22,
                   hx2, hx6, hx10, hx14, hx18, hx22,
                   xy210g, xy1422g, db, xiaob, tz
            FROM his_bl_twb
            WHERE lsh IN (
                SELECT lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 0
                UNION
                SELECT TOP 20 lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 1 ORDER BY ghrq DESC
            )
            AND rq IS NOT NULL;
            """)).ToList();

        var vitalCount = 0;
        await using (var tx = await pgConn.BeginTransactionAsync())
        {
            foreach (var v in legacyVitals)
            {
                if (!admLshToPgId.TryGetValue(v.lsh, out var adm)) continue;
                var hospDay = TryParseInt(v.zyts) ?? Math.Max(1, (v.rq.Date - adm.admitAt.Date).Days + 1);
                var (bp1Sys, bp1Dia) = ParseBp(v.xy210g);
                var (bp2Sys, bp2Dia) = ParseBp(v.xy1422g);
                var weight = TryParseDecimal(v.tz);
                var urine = TryParseInt(v.xiaob);

                var slots = new (string slot, string? tw, string? mb, string? hx, int? sys, int? dia, bool carryDaily)[]
                {
                    ("02:00", v.tw2, v.mb2, v.hx2, null, null, false),
                    ("06:00", v.tw6, v.mb6, v.hx6, null, null, false),
                    ("10:00", v.tw10, v.mb10, v.hx10, bp1Sys, bp1Dia, true),
                    ("14:00", v.tw14, v.mb14, v.hx14, bp2Sys, bp2Dia, false),
                    ("18:00", v.tw18, v.mb18, v.hx18, null, null, false),
                    ("22:00", v.tw22, v.mb22, v.hx22, null, null, false),
                };

                foreach (var s in slots)
                {
                    var temp = TryParseDecimal(s.tw);
                    var pulse = TryParseInt(s.mb);
                    var resp = TryParseInt(s.hx);
                    if (temp is null && pulse is null && resp is null && s.sys is null) continue;
                    if (temp is < 34m or > 43m) temp = null;
                    if (pulse is < 20 or > 240) pulse = null;
                    if (resp is < 5 or > 80) resp = null;

                    await pgConn.ExecuteAsync("""
                        INSERT INTO ip_vital_signs
                            (admission_id, patient_id, record_date, time_slot, hosp_day,
                             temperature, pulse, respiration, bp_systolic, bp_diastolic,
                             stool_count, urine_ml, weight_kg, recorded_by, recorded_at)
                        VALUES
                            (@AdmId, @PatientId, @RecDate, @Slot, @HospDay,
                             @Temp, @Pulse, @Resp, @Sys, @Dia,
                             @Stool, @Urine, @Weight, @RecBy, @RecAt)
                        ON CONFLICT (admission_id, record_date, time_slot) DO NOTHING;
                        """, new
                    {
                        AdmId = adm.admId,
                        PatientId = adm.patientId,
                        RecDate = v.rq.Date,
                        Slot = s.slot,
                        HospDay = hospDay,
                        Temp = temp,
                        Pulse = pulse,
                        Resp = resp,
                        Sys = s.sys,
                        Dia = s.dia,
                        Stool = s.carryDaily && !string.IsNullOrWhiteSpace(v.db) ? Truncate(v.db.Trim(), 32) : null,
                        Urine = s.carryDaily ? urine : null,
                        Weight = s.carryDaily && weight is > 1m and < 300m ? weight : null,
                        RecBy = defaultNurseId,
                        RecAt = v.rq
                    }, transaction: tx);
                    vitalCount++;
                }
            }
            await tx.CommitAsync();
        }
        Console.WriteLine($"  Restored {vitalCount} real vital sign data points.");

        // 10. Restore Real Inpatient EMR Documents (Admit Record, First Course, Daily Course)
        Console.WriteLine("\n[Step 10] Restoring real inpatient EMR documents (入院记录 / 首次病程 / 日常病程)...");
        var emrCount = 0;
        await using (var tx = await pgConn.BeginTransactionAsync())
        {
            // 10a. Admission Records
            var admEmrs = (await sqlConn.QueryAsync<LegacyAdmEmrRow>("""
                SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh, jlrq,
                       LTRIM(RTRIM(ISNULL(czryname,''))) AS author,
                       ISNULL(zstext,'') AS zstext, ISNULL(xbs,'') AS xbs,
                       ISNULL(jws,'') AS jws, ISNULL(gms,'') AS gms, ISNULL(grs,'') AS grs
                FROM his_bl_btszhzybl_main
                WHERE lsh IN (
                    SELECT lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 0
                    UNION
                    SELECT TOP 20 lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 1 ORDER BY ghrq DESC
                );
                """)).ToList();

            foreach (var e in admEmrs)
            {
                if (!admLshToPgId.TryGetValue(e.lsh, out var adm)) continue;
                var authorId = ResolveStaff(null, e.author, defaultDoctorId);
                var dt = e.jlrq ?? adm.admitAt;
                var json = JsonSerializer.Serialize(new
                {
                    chiefComplaint = e.zstext,
                    presentIllness = e.xbs,
                    pastHistory = e.jws,
                    allergyHistory = e.gms,
                    personalHistory = e.grs
                });
                await InsertEmrDocAsync(pgConn, tx, adm.patientId, null, adm.admId, "ADMIT_RECORD", "入院记录", json, authorId, dt);
                emrCount++;
            }

            // 10b. First Course Notes
            var firstNotes = (await sqlConn.QueryAsync<LegacyFirstCourseRow>("""
                SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh, jlrq, ysid,
                       LTRIM(RTRIM(ISNULL(ysname,''))) AS author,
                       ISNULL(zs,'') AS zs, ISNULL(bltdxbs,'') AS bltdxbs,
                       ISNULL(cbzd,'') AS cbzd, ISNULL(zdyj,'') AS zdyj,
                       ISNULL(jbzd,'') AS jbzd, ISNULL(zljh,'') AS zljh
                FROM his_bl_scbcjl
                WHERE lsh IN (
                    SELECT lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 0
                    UNION
                    SELECT TOP 20 lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 1 ORDER BY ghrq DESC
                );
                """)).ToList();

            foreach (var e in firstNotes)
            {
                if (!admLshToPgId.TryGetValue(e.lsh, out var adm)) continue;
                var authorId = ResolveStaff(e.ysid, e.author, defaultDoctorId);
                var dt = e.jlrq ?? adm.admitAt;
                var json = JsonSerializer.Serialize(new
                {
                    chiefComplaint = e.zs,
                    caseFeatures = e.bltdxbs,
                    preliminaryDiagnosis = e.cbzd,
                    diagnosticBasis = e.zdyj,
                    differentialDiagnosis = e.jbzd,
                    treatmentPlan = e.zljh
                });
                await InsertEmrDocAsync(pgConn, tx, adm.patientId, null, adm.admId, "FIRST_COURSE", "首次病程记录", json, authorId, dt);
                emrCount++;
            }

            // 10c. Daily Course Notes
            var dailyNotes = (await sqlConn.QueryAsync<LegacyDailyCourseRow>("""
                SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh, rcbcrq, rcbcysid,
                       LTRIM(RTRIM(ISNULL(rcbcysname, ISNULL(ysname,'')))) AS author,
                       ISNULL(rcbctext,'') AS rcbctext, ISNULL(order_content,'') AS order_content
                FROM his_bl_rcbcjl
                WHERE lsh IN (
                    SELECT lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 0
                    UNION
                    SELECT TOP 20 lsh FROM his_gh WHERE zymzid = 2 AND ISNULL(istf,0) = 0 AND ISNULL(iscyb,0) = 1 ORDER BY ghrq DESC
                );
                """)).ToList();

            foreach (var e in dailyNotes)
            {
                if (!admLshToPgId.TryGetValue(e.lsh, out var adm)) continue;
                var authorId = ResolveStaff(e.rcbcysid, e.author, defaultDoctorId);
                var dt = e.rcbcrq ?? adm.admitAt;
                var json = JsonSerializer.Serialize(new
                {
                    noteDate = dt.ToString("yyyy-MM-dd HH:mm"),
                    progressNote = e.rcbctext,
                    orderSummary = e.order_content
                });
                await InsertEmrDocAsync(pgConn, tx, adm.patientId, null, adm.admId, "DAILY_COURSE", $"日常病程记录 ({dt:MM-dd})", json, authorId, dt);
                emrCount++;
            }

            await tx.CommitAsync();
        }
        Console.WriteLine($"  Restored {emrCount} real inpatient EMR documents.");

        // 11. Restore Recent 300 Real Outpatient Registrations, Encounters, Prescriptions & Settlements
        Console.WriteLine("\n[Step 11] Restoring recent 300 real outpatient visits (his_gh zymzid=1 + his_mzcf + his_mzsf)...");
        var legacyOpVisits = (await sqlConn.QueryAsync<LegacyGhRow>("""
            SELECT TOP 300
                   LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh,
                   LTRIM(RTRIM(ISNULL(blh,''))) AS blh,
                   LTRIM(RTRIM(ISNULL(xm,''))) AS xm,
                   LTRIM(RTRIM(ISNULL(xb,''))) AS xb,
                   csrq,
                   LTRIM(RTRIM(ISNULL(sfz,''))) AS sfz,
                   LTRIM(RTRIM(ISNULL(lxdh,''))) AS lxdh,
                   LTRIM(RTRIM(ISNULL(dwdz,''))) AS dwdz,
                   LTRIM(RTRIM(ISNULL(psn_no,''))) AS psn_no,
                   LTRIM(RTRIM(ISNULL(hi_type,''))) AS hi_type,
                   LTRIM(RTRIM(ISNULL(insuplc_admdvs,''))) AS insuplc_admdvs,
                   ksid, LTRIM(RTRIM(ISNULL(ksname,''))) AS ksname,
                   bfid, cwid, LTRIM(RTRIM(ISNULL(cwhname,''))) AS cwhname,
                   ysid, LTRIM(RTRIM(ISNULL(ysname,''))) AS ysname,
                   ghrq, fpcwrq, cyrq,
                   ISNULL(iscyb, 0) AS iscyb,
                   ISNULL(yjjmoney, 0) AS yjjmoney,
                   ISNULL(fymoney, 0) AS fymoney,
                   LTRIM(RTRIM(ISNULL(lczd, ISNULL(jbname, '')))) AS lczd,
                   LTRIM(RTRIM(ISNULL(jbbm,''))) AS jbbm
            FROM his_gh
            WHERE zymzid = 1 AND ISNULL(istf, 0) = 0 AND ISNULL(LTRIM(RTRIM(lsh)),'') <> ''
            ORDER BY ghrq DESC;
            """)).ToList();

        var opLshMap = new Dictionary<string, (long regId, long encId, long patientId, long doctorId, DateTime dt)>(StringComparer.OrdinalIgnoreCase);
        await using (var tx = await pgConn.BeginTransactionAsync())
        {
            foreach (var g in legacyOpVisits)
            {
                var patientId = await ResolveOrCreatePatientAsync(g);
                var deptId = (g.ksid.HasValue && legacyDeptIdToPgId.TryGetValue(g.ksid.Value, out var dId))
                    ? dId
                    : (deptsByName.TryGetValue(g.ksname, out var dId2) ? dId2 : defaultDeptId);
                var doctorId = ResolveStaff(g.ysid, g.ysname, defaultDoctorId);
                var dt = g.ghrq ?? DateTime.Now;
                var feeType = !string.IsNullOrWhiteSpace(g.psn_no) ? "YB_LOCAL" : "SELF_PAY";

                var regId = await pgConn.ExecuteScalarAsync<long>("""
                    INSERT INTO op_registration
                        (reg_no, patient_id, dept_id, doctor_staff_id, visit_type, fee_type,
                         yb_med_type, yb_insutype, yb_insuplc_admdvs, reg_fee, reg_date,
                         reg_status, consult_status, created_by, created_at)
                    VALUES
                        (@RegNo, @PatientId, @DeptId, @DocId, 'NORMAL', @FeeType,
                         @MedType, @Insutype, @Admdvs, 5.00, @RegDate,
                         'REGISTERED', 'COMPLETED', @CreatedBy, @CreatedAt)
                    RETURNING id;
                    """, new
                {
                    RegNo = Truncate(g.lsh, 32),
                    PatientId = patientId,
                    DeptId = deptId,
                    DocId = doctorId,
                    FeeType = feeType,
                    MedType = feeType == "YB_LOCAL" ? "11" : null,
                    Insutype = string.IsNullOrWhiteSpace(g.hi_type) ? null : Truncate(g.hi_type, 16),
                    Admdvs = string.IsNullOrWhiteSpace(g.insuplc_admdvs) ? null : Truncate(g.insuplc_admdvs, 16),
                    RegDate = dt.Date,
                    CreatedBy = adminStaffId,
                    CreatedAt = dt
                }, transaction: tx);

                var encId = await pgConn.ExecuteScalarAsync<long>("""
                    INSERT INTO op_encounter
                        (registration_id, patient_id, doctor_staff_id, primary_diag_code, primary_diag_name, started_at, completed_at)
                    VALUES
                        (@RegId, @PatientId, @DocId, @DiagCode, @DiagName, @Dt, @Dt)
                    RETURNING id;
                    """, new
                {
                    RegId = regId,
                    PatientId = patientId,
                    DocId = doctorId,
                    DiagCode = string.IsNullOrWhiteSpace(g.jbbm) ? null : Truncate(g.jbbm, 32),
                    DiagName = string.IsNullOrWhiteSpace(g.lczd) ? "门诊随诊" : Truncate(g.lczd, 200),
                    Dt = dt
                }, transaction: tx);

                opLshMap[g.lsh] = (regId, encId, patientId, doctorId, dt);
            }
            await tx.CommitAsync();
        }

        // Restore prescriptions (his_mzcf) & settlements (his_mzsf) for these 300 outpatient visits
        var opLshList = opLshMap.Keys.ToList();
        var legacyOpRx = (await sqlConn.QueryAsync<LegacyOpRxRow>("""
            SELECT LTRIM(RTRIM(ISNULL(lsh,''))) AS lsh,
                   LTRIM(RTRIM(ISNULL(ypbm,''))) AS ypbm,
                   LTRIM(RTRIM(ISNULL(ypname,''))) AS ypname,
                   LTRIM(RTRIM(ISNULL(ggname,''))) AS ggname,
                   LTRIM(RTRIM(ISNULL(dwname,''))) AS dwname,
                   ISNULL(sl, 1) AS sl,
                   ISNULL(xj, 0) AS xj,
                   ISNULL(ssmoney, ISNULL(bmoney, 0)) AS amount,
                   LTRIM(RTRIM(ISNULL(pc,''))) AS pc,
                   LTRIM(RTRIM(ISNULL(ypyf,''))) AS ypyf,
                   rq
            FROM his_mzcf
            WHERE lsh IN (SELECT TOP 300 lsh FROM his_gh WHERE zymzid = 1 AND ISNULL(istf,0) = 0 ORDER BY ghrq DESC)
              AND ISNULL(istf, 0) = 0;
            """)).ToList();

        var rxCount = 0;
        var rxItemCount = 0;
        await using (var tx = await pgConn.BeginTransactionAsync())
        {
            foreach (var grp in legacyOpRx.GroupBy(x => x.lsh, StringComparer.OrdinalIgnoreCase))
            {
                if (!opLshMap.TryGetValue(grp.Key, out var op)) continue;
                var totalAmt = Math.Round(grp.Sum(x => x.amount), 2);
                var rxId = await pgConn.ExecuteScalarAsync<long>("""
                    INSERT INTO op_prescription
                        (rx_no, encounter_id, patient_id, rx_type, status, total_amount, doctor_staff_id, created_at)
                    VALUES
                        (@RxNo, @EncId, @PatientId, 'WESTERN', 'DISPENSED', @Total, @DocId, @Dt)
                    RETURNING id;
                    """, new
                {
                    RxNo = Truncate($"RX{grp.Key}", 32),
                    EncId = op.encId,
                    PatientId = op.patientId,
                    Total = totalAmt,
                    DocId = op.doctorId,
                    Dt = op.dt
                }, transaction: tx);
                rxCount++;

                foreach (var item in grp)
                {
                    var hasDrug = drugsByCode.TryGetValue(item.ypbm, out var d);
                    await pgConn.ExecuteAsync("""
                        INSERT INTO op_prescription_item
                            (prescription_id, item_type, item_id, item_code, item_name, spec, frequency, route, quantity, unit, unit_price, amount)
                        VALUES
                            (@RxId, 'DRUG', @ItemId, @Code, @Name, @Spec, @Freq, @Route, @Qty, @Unit, @Price, @Amt);
                        """, new
                    {
                        RxId = rxId,
                        ItemId = hasDrug ? d.id : 1L,
                        Code = Truncate(string.IsNullOrWhiteSpace(item.ypbm) ? "DRUG" : item.ypbm, 64),
                        Name = Truncate(string.IsNullOrWhiteSpace(item.ypname) ? "药品" : item.ypname, 200),
                        Spec = string.IsNullOrWhiteSpace(item.ggname) ? null : Truncate(item.ggname, 100),
                        Freq = string.IsNullOrWhiteSpace(item.pc) ? null : Truncate(item.pc, 32),
                        Route = string.IsNullOrWhiteSpace(item.ypyf) ? null : Truncate(item.ypyf, 32),
                        Qty = item.sl > 0 ? item.sl : 1m,
                        Unit = Truncate(string.IsNullOrWhiteSpace(item.dwname) ? "盒" : item.dwname, 16),
                        Price = item.xj >= 0 ? item.xj : 0m,
                        Amt = Math.Round(item.amount, 2)
                    }, transaction: tx);
                    rxItemCount++;
                }
            }
            await tx.CommitAsync();
        }
        Console.WriteLine($"  Restored {opLshMap.Count} outpatient registrations/encounters, {rxCount} prescriptions ({rxItemCount} items).");

        // 12. Restore Legacy Order Templates (his_bl_yzmbmain + his_bl_yzmbmxx -> dict_order_template)
        Console.WriteLine("\n[Step 12] Restoring real legacy order templates (his_bl_yzmbmain -> dict_order_template)...");
        var tplMains = (await sqlConn.QueryAsync<(int xmid, int? ksid, string ksname, string xmname)>(
            "SELECT xmid, ksid, LTRIM(RTRIM(ISNULL(ksname,''))) AS ksname, LTRIM(RTRIM(ISNULL(xmname,''))) AS xmname FROM his_bl_yzmbmain WHERE ISNULL(LTRIM(RTRIM(xmname)),'') <> '';")).ToList();
        var tplItems = (await sqlConn.QueryAsync<(int xmid, string itemname, string hisxmname)>(
            "SELECT xmid, LTRIM(RTRIM(ISNULL(itemname,''))) AS itemname, LTRIM(RTRIM(ISNULL(hisxmname,''))) AS hisxmname FROM his_bl_yzmbmxx;"))
            .GroupBy(x => x.xmid).ToDictionary(g => g.Key, g => g.ToList());

        var tplInserted = 0;
        foreach (var m in tplMains)
        {
            var exists = await pgConn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dict_order_template WHERE name = @Name;", new { Name = Truncate(m.xmname, 120) });
            if (exists > 0) continue;

            var items = tplItems.GetValueOrDefault(m.xmid) ?? new();
            var itemsJson = JsonSerializer.Serialize(items.Select(i => new
            {
                itemName = string.IsNullOrWhiteSpace(i.hisxmname) ? i.itemname : i.hisxmname,
                itemType = "TREATMENT",
                quantity = 1
            }));
            long? deptId = m.ksid.HasValue && legacyDeptIdToPgId.TryGetValue(m.ksid.Value, out var dId) ? dId : null;
            await pgConn.ExecuteAsync("""
                INSERT INTO dict_order_template (name, scope, dept_id, items_json, is_active)
                VALUES (@Name, @Scope, @DeptId, @ItemsJson::jsonb, TRUE);
                """, new
            {
                Name = Truncate(m.xmname, 120),
                Scope = deptId.HasValue ? "DEPT" : "HOSPITAL",
                DeptId = deptId,
                ItemsJson = itemsJson
            });
            tplInserted++;
        }
        Console.WriteLine($"  Restored {tplInserted} legacy order templates.");

        Console.WriteLine("\n======================================================================");
        Console.WriteLine(" Full Legacy HIS State Restoration Completed Successfully!");
        Console.WriteLine("======================================================================");
    }

    private static async Task InsertEmrDocAsync(
        NpgsqlConnection pgConn, NpgsqlTransaction tx,
        long patientId, long? encounterId, long? admissionId,
        string docType, string title, string contentJson, long authorId, DateTime dt)
    {
        var docId = await pgConn.ExecuteScalarAsync<long>("""
            INSERT INTO emr_document
                (scene, patient_id, encounter_id, admission_id, doc_type, title, status, current_version, author_id, signed_at, created_at, updated_at)
            VALUES
                ('INPATIENT', @PatientId, @EncId, @AdmId, @DocType, @Title, 'SIGNED', 1, @AuthorId, @Dt, @Dt, @Dt)
            RETURNING id;
            """, new
        {
            PatientId = patientId,
            EncId = encounterId,
            AdmId = admissionId,
            DocType = docType,
            Title = Truncate(title, 120),
            AuthorId = authorId,
            Dt = dt
        }, transaction: tx);

        await pgConn.ExecuteAsync("""
            INSERT INTO emr_document_version (document_id, version_no, content_json, saved_by, saved_at)
            VALUES (@DocId, 1, @Json::jsonb, @AuthorId, @Dt);
            """, new { DocId = docId, Json = contentJson, AuthorId = authorId, Dt = dt }, transaction: tx);
    }

    private static string Truncate(string s, int maxLen) => s.Length <= maxLen ? s : s[..maxLen];

    private static decimal? TryParseDecimal(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return decimal.TryParse(s.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static int? TryParseInt(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (int.TryParse(s.Trim(), out var v)) return v;
        if (decimal.TryParse(s.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return (int)Math.Round(d);
        return null;
    }

    private static (int? sys, int? dia) ParseBp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, null);
        var parts = raw.Trim().Split(['/', '\\', '-'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            var s = TryParseInt(parts[0]);
            var d = TryParseInt(parts[1]);
            if (s is > 40 and < 300 && d is > 20 and < 200) return (s, d);
        }
        return (null, null);
    }

    private static string MapMrFeeCategory(int xmsfid) => xmsfid switch
    {
        1 => "WESTERN_MED",
        2 => "PATENT_TCM",
        3 or 23 => "HERBAL_MED",
        7 => "LAB_DIAG",
        6 or 8 or 21 or 22 or 25 or 26 => "IMAGING_DIAG",
        18 => "NURSING",
        27 or 31 => "BED",
        24 or 32 => "MATERIAL",
        29 => "TCM_TREATMENT",
        4 or 5 or 9 or 10 or 11 or 13 or 14 or 16 or 19 => "GENERAL_TREATMENT",
        _ => "GENERAL_SERVICE"
    };

    private sealed class LegacyBedRow { public int bcid { get; init; } public int bfid { get; init; } public string bch { get; init; } = ""; public string bcname { get; init; } = ""; public decimal money { get; init; } public bool issy { get; init; } }
    private sealed class LegacyGhRow { public string lsh { get; init; } = ""; public string blh { get; init; } = ""; public string xm { get; init; } = ""; public string xb { get; init; } = ""; public DateTime? csrq { get; init; } public string sfz { get; init; } = ""; public string lxdh { get; init; } = ""; public string dwdz { get; init; } = ""; public string psn_no { get; init; } = ""; public string hi_type { get; init; } = ""; public string insuplc_admdvs { get; init; } = ""; public int? ksid { get; init; } public string ksname { get; init; } = ""; public int? bfid { get; init; } public int? cwid { get; init; } public string cwhname { get; init; } = ""; public int? ysid { get; init; } public string ysname { get; init; } = ""; public DateTime? ghrq { get; init; } public DateTime? fpcwrq { get; init; } public DateTime? cyrq { get; init; } public bool iscyb { get; init; } public decimal yjjmoney { get; init; } public decimal fymoney { get; init; } public string lczd { get; init; } = ""; public string jbbm { get; init; } = ""; }
    private sealed class LegacyDepositRow { public string lsh { get; init; } = ""; public string id { get; init; } = ""; public decimal amoney { get; init; } public int? czryid { get; init; } public DateTime? jqrq { get; init; } public bool istf { get; init; } public int zffsid { get; init; } }
    private sealed class LegacyOrderRow { public string lsh { get; init; } = ""; public int yzlxid { get; init; } public string yzlxname { get; init; } = ""; public string zsnew { get; init; } = ""; public string zsbj { get; init; } = ""; public string ypbm { get; init; } = ""; public string ypname { get; init; } = ""; public string yztext { get; init; } = ""; public string bcyl { get; init; } = ""; public string yldw { get; init; } = ""; public string pc { get; init; } = ""; public string ypyf { get; init; } = ""; public decimal sl { get; init; } public decimal zxdj { get; init; } public decimal amoney { get; init; } public DateTime? szsj { get; init; } public DateTime? hsshrq { get; init; } public DateTime? endysrq { get; init; } public DateTime? endhsrq { get; init; } public bool issh { get; init; } public bool iszx { get; init; } public bool isend { get; init; } public bool iszf { get; init; } public int? cfysid { get; init; } public string ysname { get; init; } = ""; public int? hsshczryid { get; init; } public string hsshczryname { get; init; } = ""; public int? endysid { get; init; } public int? endhsshczryid { get; init; } public string xsdwname { get; init; } = ""; }
    private sealed class LegacyIpChargeRow { public string lsh { get; init; } = ""; public string code { get; init; } = ""; public string name { get; init; } = ""; public decimal qty { get; init; } public decimal unit_price { get; init; } public decimal amount { get; init; } public int xmsflxid { get; init; } public DateTime? charge_dt { get; init; } public int? ysid { get; init; } }
    private sealed class LegacyIpSettleRow { public string lsh { get; init; } = ""; public string id { get; init; } = ""; public DateTime? jzrq { get; init; } public int? czryid { get; init; } public decimal amoney { get; init; } public decimal yb_fund { get; init; } public decimal yb_acct { get; init; } public decimal self_pay { get; init; } public string mdtrt_id { get; init; } = ""; public string selt_id { get; init; } = ""; }
    private sealed class LegacyVitalRow { public string lsh { get; init; } = ""; public DateTime rq { get; init; } public string? zyts { get; init; } public string? tw2 { get; init; } public string? tw6 { get; init; } public string? tw10 { get; init; } public string? tw14 { get; init; } public string? tw18 { get; init; } public string? tw22 { get; init; } public string? mb2 { get; init; } public string? mb6 { get; init; } public string? mb10 { get; init; } public string? mb14 { get; init; } public string? mb18 { get; init; } public string? mb22 { get; init; } public string? hx2 { get; init; } public string? hx6 { get; init; } public string? hx10 { get; init; } public string? hx14 { get; init; } public string? hx18 { get; init; } public string? hx22 { get; init; } public string? xy210g { get; init; } public string? xy1422g { get; init; } public string? db { get; init; } public string? xiaob { get; init; } public string? tz { get; init; } }
    private sealed class LegacyAdmEmrRow { public string lsh { get; init; } = ""; public DateTime? jlrq { get; init; } public string author { get; init; } = ""; public string zstext { get; init; } = ""; public string xbs { get; init; } = ""; public string jws { get; init; } = ""; public string gms { get; init; } = ""; public string grs { get; init; } = ""; }
    private sealed class LegacyFirstCourseRow { public string lsh { get; init; } = ""; public DateTime? jlrq { get; init; } public int? ysid { get; init; } public string author { get; init; } = ""; public string zs { get; init; } = ""; public string bltdxbs { get; init; } = ""; public string cbzd { get; init; } = ""; public string zdyj { get; init; } = ""; public string jbzd { get; init; } = ""; public string zljh { get; init; } = ""; }
    private sealed class LegacyDailyCourseRow { public string lsh { get; init; } = ""; public DateTime? rcbcrq { get; init; } public int? rcbcysid { get; init; } public string author { get; init; } = ""; public string rcbctext { get; init; } = ""; public string order_content { get; init; } = ""; }
    private sealed class LegacyOpRxRow { public string lsh { get; init; } = ""; public string ypbm { get; init; } = ""; public string ypname { get; init; } = ""; public string ggname { get; init; } = ""; public string dwname { get; init; } = ""; public decimal sl { get; init; } public decimal xj { get; init; } public decimal amount { get; init; } public string pc { get; init; } = ""; public string ypyf { get; init; } = ""; public DateTime? rq { get; init; } }
}
