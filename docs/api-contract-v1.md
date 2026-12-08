# 新 HIS 核心 API 契约规范（`/api/v1`，V0.4）

> 对应主文档：[new-his-development-guide.md](file:///c:/Users/27949/Desktop/yy/new-his-development-guide.md)（第 10 节，V0.4 基线）  
> 对应表结构：[database-schema-postgresql.md](file:///c:/Users/27949/Desktop/yy/docs/database-schema-postgresql.md)（V0.4）  
> 契约风格：RESTful JSON + OpenAPI 3.1 + RFC 9457 Problem Details

---

## 一、全局请求与响应约定

### 1. 通用请求头
- `Authorization: Bearer <jwt>`：用户认证令牌（后端独立解析员工工号、科室、病区与角色权限）。
- `X-Correlation-Id: <uuid>`：链路追踪 ID（未传则由网关生成并回传）。
- `Idempotency-Key: <uuid>`：**所有财务、挂号、医嘱提交/审核/执行、发药、退费写接口必填**，由后端落库 `int_idempotency_key` 防重。强制租约约束：`HttpClient.Timeout(TestMS) + 15s < int_idempotency_key` 租约时长（如 TestMS 硬超时 `30s`、幂等租约 `60s`）；租约超时接管时必须生成新 `lease_token`，所有写回强制携带 `WHERE lease_token = @mine`，且接管方严禁重新调用外部医保接口，仅允许查证。所有写接口须遵守主文档第 9.7 节患者级根锁与全局跨表锁序，本地事务阶段遇 `40P01`/`55P03` 自动整事务重试最多 2 次并沿用原幂等键。
- `If-Match: "<rowVersion>"`（或在 Body 中传 `rowVersion`）：状态迁移与修改接口用于乐观并发校验，版本冲突返回 `409 Conflict`。

### 2. 标准错误响应（RFC 9457 Problem Details）
```json
{
  "type": "https://his.internal/errors/ORDER_NOT_VERIFIED",
  "title": "医嘱尚未审核，无法执行",
  "status": 422,
  "code": "ORDER_NOT_VERIFIED",
  "detail": "医嘱 ORD202612080012 当前状态为 SUBMITTED，需先在护士站完成医嘱审核。",
  "traceId": "9f8c2a1d-3c7b-4f12-b09e-22a11c3d8e11"
}
```

### 3. 核心业务错误码表

| HTTP 状态码 | 业务错误码 (`code`) | 含义与前端处理建议 |
| :--- | :--- | :--- |
| `400` | `VALIDATION_FAILED` | 参数校验失败，展示字段级错误提示 |
| `401` | `UNAUTHORIZED` | 登录失效，跳转登录页（保留草稿） |
| `403` | `FORBIDDEN_SCOPE` | 无权限或越出当前科室/病区范围 |
| `409` | `CONCURRENCY_CONFLICT` | 数据已被他人修改（`rowVersion` 不一致），提示刷新后重试 |
| `409` | `IDEMPOTENCY_CONFLICT` | 同一 `Idempotency-Key` 但请求体不同，拒绝执行 |
| `409` | `IDEMPOTENCY_IN_PROGRESS` | 相同 `Idempotency-Key` 的请求正在执行中（`PROCESSING`），禁止重复点击，提示稍候 |
| `409` | `BED_ALREADY_OCCUPIED` | 目标床位刚被其他患者占用，刷新病区床位图重选 |
| `422` | `REG_CANNOT_CANCEL_AFTER_CONSULT` | 患者已接诊或已收费，需先取消接诊/退费后再退号 |
| `422` | `ADMISSION_NOT_IN_WARD` | 患者未完成护士站入区分床，暂不可执行住院医嘱 |
| `422` | `ORDER_INVALID_TRANSITION` | 非法状态流转（例如对已作废医嘱点击审核） |
| `422` | `ORDER_GROUP_INCOMPLETE` | 成组医嘱（`group_no IS NOT NULL`）禁止半组操作，前端须默认整组勾选并提交全部同组有效医嘱 |
| `422` | `YB_PARTIAL_REFUND_REQUIRES_RESETTLE` | 医保结算单不支持直接部分红冲，须走 `YB_CANCEL_AND_RESETTLE` 全退重结模式 |
| `422` | `STOCK_INSUFFICIENT` | 药品或耗材批次可用库存不足 |
| `422` | `DEPOSIT_INSUFFICIENT` | 住院预交金余额不足且超过科室欠费额度 |
| `422` | `RECONCILE_BLOCKED_BY_PENDING_TX` | 当日存在 `PENDING_YB` / `YB_TIMEOUT_UNKNOWN` / `RESETTLE_PENDING` 单据或未清零补偿任务，禁止发起 `3201`/`3202` 日结对账 |
| `502` | `YB_GATEWAY_ERROR` | 医保 `TestMS` 网关异常，提示可重试或转人工对账 |
| `502` | `LIS_SOURCE_UNAVAILABLE` | 现网 LIS 数据库（`192.168.20.3`）暂时不可达，回退显示本地缓存 |
| `504` | `YB_TIMEOUT_UNKNOWN` | 医保正式结算（`2207`/`2304`）超时且结果未知，本地已锁定关联费用单据，禁止重复结算，引导收费员点击“查证医保状态”调用 `verify-status`（`5203`） |
| `502 / 504` | `YB_RESETTLE_INCOMPLETE` | 医保部分退费中，原单 `2208`/`2305` 已撤销成功，但剩余有效项 `2207`/`2304` 重结失败或超时；严禁重调退费，引导收费员调用 `verify-status`（超时未知时）或 `resume-resettle` 续办剩余项目重结 |

### 4. 状态透明化响应规范（消灭前端无提示置灰）
所有涉及状态机的单据（挂号、住院、医嘱、处方）在详情或列表项中统一携带动作能力字段：
```json
{
  "status": "SUBMITTED",
  "allowedActions": ["VERIFY", "VOID"],
  "disabledReasons": {
    "EXECUTE": "医嘱尚未通过护士站审核，审核后可执行"
  }
}
```

---

## 二、核心闭环接口清单

### 模块 1：患者主索引与门诊挂号（`Patients` & `Outpatient`）

| 方法 | 路径 | 说明 | 幂等/锁 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/v1/patients` | 按姓名/身份证/病历号/拼音码检索患者 | — |
| `POST` | `/api/v1/patients` | 新建患者档案（按身份证去重校验） | 幂等键 |
| `POST` | `/api/v1/outpatient/registrations` | 门诊挂号（支持自费/医保，允许 0 元号） | 幂等键 |
| `POST` | `/api/v1/outpatient/registrations/{id}/cancel` | 退号作废（**0 元号直接作废**；已收费号自动触发挂号费红冲） | 幂等键 + 乐观锁 |
| `GET` | `/api/v1/outpatient/waitlist` | 查询门诊待诊/就诊中/已就诊列表（受 `OP_WAITLIST_SCOPE` 参数控制按科室或本人） | — |

#### 示例：`POST /api/v1/outpatient/registrations`
```json
// Request
{
  "patientId": 1001,
  "deptId": 10,
  "doctorStaffId": null,
  "visitType": "NORMAL",
  "feeType": "SELF_PAY",
  "regFee": 0.00
}

// Response (201 Created)
{
  "id": 5001,
  "regNo": "MZ202612080001",
  "patientId": 1001,
  "regStatus": "REGISTERED",
  "consultStatus": "WAITING",
  "regFee": 0.00,
  "rowVersion": 1,
  "allowedActions": ["START_CONSULT", "CANCEL"],
  "disabledReasons": {}
}
```

---

### 模块 2：门诊医生站与住院证（`Outpatient`）

| 方法 | 路径 | 说明 | 幂等/锁 |
| :--- | :--- | :--- | :--- |
| `POST` | `/api/v1/outpatient/registrations/{id}/start-consult` | 开始接诊（`WAITING → IN_CONSULTATION`），返回患者统一工作台上下文 | 乐观锁 |
| `POST` | `/api/v1/outpatient/registrations/{id}/cancel-consult` | 取消接诊（`IN_CONSULTATION → WAITING`），校验该就诊下无已提交有效处方/收费记录方可回退 | 乐观锁 |
| `PUT` | `/api/v1/outpatient/encounters/{encounterId}` | 仅更新结构化接诊状态与诊断摘要（门诊病历正文统一由模块 7 `PUT /api/v1/emr/documents/{documentId}` 写入，后端同事务同步回写 `op_encounter`，严禁两套入口同时编辑病历正文） | 乐观锁 |
| `POST` | `/api/v1/outpatient/encounters/{encounterId}/prescriptions` | 开立西药/中药/检验检查/治疗处方 | 幂等键 |
| `POST` | `/api/v1/outpatient/encounters/{encounterId}/admission-notices` | 开立**入院通知单（住院证）** | 幂等键 |
| `POST` | `/api/v1/outpatient/encounters/{encounterId}/complete` | 结束接诊（`IN_CONSULTATION → COMPLETED`） | 乐观锁 |

#### 示例：`POST /api/v1/outpatient/encounters/{encounterId}/admission-notices`
```json
// Request
{
  "targetDeptId": 10,
  "targetWardId": 101,
  "admitDiagCode": "K21.9",
  "admitDiagName": "胃食管反流病；升结肠息肉待查",
  "prepaySuggest": 2000.00
}

// Response (201 Created)
{
  "id": 8001,
  "noticeNo": "ZYZ202612080001",
  "status": "ISSUED",
  "targetDeptName": "消化内科",
  "targetWardName": "内科一病区"
}
```

---

### 模块 3：住院登记、预交金与入区分床（`Billing` & `Inpatient`）

| 方法 | 路径 | 说明 | 幂等/锁 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/v1/inpatient/admission-notices` | 收费室查询待办入院的住院证列表 | — |
| `POST` | `/api/v1/inpatient/admissions` | 办理住院登记（生成住院号 `zyh`，状态 `REGISTERED`，**不强制选床**） | 幂等键 |
| `POST` | `/api/v1/inpatient/admissions/{admissionId}/deposits` | 缴纳或退还预交金（事务内行锁写入 `fin_deposit_ledger`） | 幂等键 |
| `GET` | `/api/v1/inpatient/wards/{wardId}/beds` | 查询病区床位图与占用状态 | — |
| `POST` | `/api/v1/inpatient/admissions/{admissionId}/enter-ward` | **护士站入区分床**（`REGISTERED → IN_WARD`，锁定并占用床位并写 `ip_bed_transfer`） | 幂等键 + 乐观锁 |
| `POST` | `/api/v1/inpatient/admissions/{admissionId}/transfer-bed` | **患者换床/转科**（原子释放旧床、占用新床并写入 `ip_bed_transfer`） | 幂等键 + 乐观锁 |
| `POST` | `/api/v1/inpatient/admissions/{admissionId}/order-discharge` | **医生开立出院通知**（`IN_WARD → DISCHARGE_ORDERED`，校验未停长期医嘱；床位继续保持占用） | 幂等键 + 乐观锁 |
| `POST` | `/api/v1/inpatient/admissions/{admissionId}/cancel-discharge-order` | **出院结算前召回/取消出院通知**（`DISCHARGE_ORDERED → IN_WARD`） | 乐观锁 |
| `POST` | `/api/v1/inpatient/admissions/{admissionId}/reopen` | **出院结算后召回**（P1 收尾实现）：依次执行 `2305`（撤销住院结算）→ `2405`（撤销出院登记）→ 住院状态回 `IN_WARD`（原床未占则恢复占床，已被新患者占用则置为待重新分床） | 幂等键 + 乐观锁 |

#### 示例：`POST /api/v1/inpatient/admissions/{admissionId}/enter-ward`
```json
// Request
{
  "wardId": 101,
  "bedId": 10105,
  "attendingDoctorId": 205,
  "rowVersion": 1
}

// Response (200 OK)
{
  "admissionId": 9001,
  "admNo": "ZY2026120801",
  "status": "IN_WARD",
  "bedNo": "05床",
  "enteredWardAt": "2026-12-08T14:05:00+08:00",
  "rowVersion": 2
}
```

---

### 模块 4：住院医嘱开立、护士审核与执行计费（`Orders` — 核心痛点重构）

| 方法 | 路径 | 说明 | 幂等/锁 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/v1/inpatient/admissions/{admissionId}/orders` | 查询患者住院医嘱（支持按长/临、状态筛选，附带 `allowedActions`） | — |
| `POST` | `/api/v1/inpatient/admissions/{admissionId}/orders/batch` | 医生批量开立医嘱或引用组套（**无需传执行护士**，可直接 `SUBMITTED`） | 幂等键 |
| `POST` | `/api/v1/inpatient/orders/{orderId}/stop` | 医生下达停嘱/撤回（支持 `EXECUTING` 长期医嘱，以及处于 `VERIFIED` 尚未首次执行的长期/临时医嘱，同事务行锁校验无有效执行记录后迁入 `STOP_REQUESTED`，交由护士确认停嘱转 `STOPPED`） | 乐观锁 |
| `POST` | `/api/v1/inpatient/orders/confirm-stop-batch` | **护士批量确认停嘱**（`STOP_REQUESTED → STOPPED`，记录 `stop_verified_by`） | 幂等键 + 乐观锁 |
| `POST` | `/api/v1/inpatient/orders/{orderId}/void` | 医生作废未审核医嘱 | 乐观锁 |
| `POST` | `/api/v1/inpatient/orders/verify-batch` | **护士站批量医嘱审核**（`SUBMITTED → VERIFIED`，自动记当前登录护士为 `verified_by`） | 幂等键 |
| `POST` | `/api/v1/inpatient/orders/execute-batch` | **护士站批量医嘱执行并计费**（写入 `ip_order_execution` + `fin_charge_item`；药品先按 `inv_stock_batch.id ASC` 锁全候选批次再在内存按 `(expiry_date, id)` 做 FEFO 分配，写入 `PENDING` 发药单并累加 `qty_reserved`，不扣 `qty_available`） | 幂等键 + 乐观锁 |
| `POST` | `/api/v1/inpatient/executions/{executionId}/reverse` | 撤销执行并自动生成负向红冲费用（成组医嘱按 `(group_no, exec_date, exec_seq)` 整组撤销，更新 `ip_order_execution.exec_status = REVERSED`；若关联发药单仍为 `PENDING`，同步取消发药单并释放原批次 `qty_reserved`；已发药则生成退药申请） | 幂等键 + 乐观锁 |

> **成组医嘱（`group_no IS NOT NULL`）后端整组联动校验规则**：
> 1. **开立与组号冻结**：`group_no` 仅由后端序列 `ip_order_group_seq` 统一分配，禁止前端自造或跨天复用；同一 `admission_id + group_no` 下的同组医嘱强制校验频次（`frequency`）、给药途径（`route`）与执行科室（`exec_dept_id`）完全一致，且组内一旦存在 `status <> 'DRAFT'` 成员即成员冻结，禁止继续追加新成员。
> 2. **整组联动与单条自动扩组**：对成组医嘱执行批量审核（`verify-batch`）、批量执行（`execute-batch`）、护士确认停嘱（`confirm-stop-batch`）时，后端必须校验请求覆盖该成组下全部有效前置状态成员，漏选即拒绝并返回 `422 ORDER_GROUP_INCOMPLETE`；单条路径 `orders/{orderId}/stop`、`orders/{orderId}/void`、`executions/{executionId}/reverse` 在服务端自动扩组（`SELECT ... WHERE admission_id = @a AND group_no = @g ORDER BY id FOR UPDATE`），校验同组所有成员处于合法一致前置状态，否则返回 `422 ORDER_GROUP_INCOMPLETE`。
> 3. **组级并发版本校验**：对于成组医嘱，`If-Match` / `rowVersion` 以同组全部成员的 `SUM(row_version)` 作为组级版本凭证（避免 `max` 漏检同组低版本成员变更）。
> 4. **整组执行撤销**：`executions/{executionId}/reverse` 按 `(group_no, exec_date, exec_seq)` 整组撤销执行、生成负向红冲并取消关联 `PENDING` 发药单。

#### 示例：`POST /api/v1/inpatient/orders/execute-batch`
```json
// Request
{
  "admissionId": 9001,
  "execDate": "2026-12-08",
  "items": [
    { "orderId": 30001, "rowVersion": 2, "execSeq": 1 },
    { "orderId": 30002, "rowVersion": 1, "execSeq": 1 }
  ]
}

// Response (200 OK)
{
  "executedCount": 2,
  "totalBilledAmount": 168.50,
  "executedBy": "韩雪敏",
  "executedAt": "2026-12-08T14:20:15+08:00",
  "results": [
    {
      "orderId": 30001,
      "orderNo": "ORD202612080001",
      "executionId": 70001,
      "status": "EXECUTED",
      "amount": 32.40
    }
  ]
}
```

---

### 模块 5：收费结算、退费与药房发药（`Billing` & `Pharmacy`）

| 方法 | 路径 | 说明 | 幂等/锁 |
| :--- | :--- | :--- | :--- |
| `POST` | `/api/v1/billing/outpatient/pre-settle` | 门诊收费试算（含医保预结算试算，返回统筹/个账/自付拆分） | — |
| `POST` | `/api/v1/billing/outpatient/settle` | 门诊正式结算（写入 `fin_settlement` + `fin_payment` + 触发发药队列） | 幂等键 |
| `POST` | `/api/v1/billing/settlements/{settlementId}/refund` | 门诊/住院结算退费（自费支持部分红冲；医保部分退须走 `YB_CANCEL_AND_RESETTLE` 两段式全退重结，校验已退药） | 幂等键 + 乐观锁 |
| `POST` | `/api/v1/billing/settlements/{origSettlementId}/resume-resettle` | **医保部分退费半程失败恢复**：针对原单已撤销（`REFUNDED`）但剩余有效项尚未结算完成（`RESETTLE_PENDING`）的场景，续办剩余项目医保重结（`settle_type = RESETTLE`）；若重结仍失败则保留在 `RESETTLE_PENDING`（不转 `FAILED`），严禁再次触发 `2208`/`2305` | 幂等键 + 乐观锁 |
| `POST` | `/api/v1/billing/settlements/{settlementId}/abandon-resettle` | **人工放弃医保重结**：将处于 `RESETTLE_PENDING` 的重结单转入终态 `ABANDONED`，释放剩余预占库存或供转自费另结 | 幂等键 + 乐观锁 |
| `GET` | `/api/v1/billing/inpatient/admissions/{admissionId}/fee-summary` | 住院一日清单与总费用汇总（对比预交金余额） | — |
| `POST` | `/api/v1/billing/inpatient/admissions/{admissionId}/discharge-settle` | 住院出院结算（`DISCHARGE_ORDERED → DISCHARGED`）：在 `ip_admission FOR UPDATE` 患者锁内，先自动补算从 `entered_ward_at` 到 `LEAST(today, discharge)` 缺失的 `BED_AUTO` 床位费（`INSERT ... ON CONFLICT DO NOTHING`），再校验停嘱、未执行项与预交金冲抵（多退少补），成功时在同一本地事务内原子释放 `sys_bed`（`bed_status = 'VACANT'`, `current_adm_id = NULL`） | 幂等键 + 乐观锁 |
| `GET` | `/api/v1/pharmacy/dispense-queue` | 药房待发药队列（门诊/住院；仅展示 `status = 'PENDING'` 的正式待发药单，屏蔽 `RESERVED_PENDING_PAY`） | — |
| `POST` | `/api/v1/pharmacy/dispenses/{dispenseId}/confirm` | **确认发药（全系统唯一实扣 `inv_stock_batch.qty_available` 的入口，核销预占批次 `qty_available -= qty` 且 `qty_reserved -= qty` 并写 `DISPENSE_OUT` 流水；手工换批时将新旧 `batch_id` 合并去重后按 `id ASC` 一次性 `FOR UPDATE` 加锁，再释放旧批次 `qty_reserved` 并实扣新批次）** | 幂等键 + 行锁 |
| `POST` | `/api/v1/pharmacy/dispenses/{dispenseId}/return` | 药房退药入库（支持多次部分退药，四步同事务原子落地：① `UPDATE inv_dispense_item SET returned_qty = returned_qty + @q WHERE id = @orig AND returned_qty + @q <= quantity`（0 行拒绝防超退）→ ② 同法更新 `fin_charge_item.refunded_qty` → ③ 写 `RETURN_IN` 库存流水 → ④ 写带 `return_dispense_item_id` 的负数费用行，住院标 `yb_upload_status = 'NOT_UPLOADED'` 且出院 `2303` 前须通过 `2301` 负数或 `2302` 补传完成） | 幂等键 + 行锁 |

#### 示例：`POST /api/v1/billing/settlements/{settlementId}/refund`
```json
// Request（refundMode 支持 FULL / PARTIAL_SELF_PAY / YB_CANCEL_AND_RESETTLE）
{
  "refundMode": "YB_CANCEL_AND_RESETTLE",
  "refundChargeItemIds": [91002],
  "reason": "患者改换检验项目",
  "rowVersion": 1
}

// Response (200 OK)
{
  "refundMode": "YB_CANCEL_AND_RESETTLE",
  "reversedSettlementId": 60012,
  "newSettlementId": 60013,
  "refundDeltaAmount": 58.50,
  "newYbFundPay": 112.00,
  "newSelfPay": 36.20
}
```

---

### 模块 6：LIS 检验报告、内镜报告与医保适配（`Integration`）

| 方法 | 路径 | 说明 | 备注 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/v1/integration/lis/reports` | 查询患者 LIS 检验报告（入参：`patientId` / `admissionId` / `refresh=true`） | 自动执行两级匹配（`sqdh` 精确 + 姓名/时间窗兜底） |
| `GET` | `/api/v1/integration/exam/reports` | 查询患者内镜/PACS 检查报告列表 | 预留标准外链 `reportUrl` |
| `POST` | `/api/v1/integration/exam/reports/callback` | 外部内镜/PACS 工作站报告回写接口 | 幂等键（按 `extReportId` 幂等） |
| `POST` | `/api/v1/integration/yb/read-card` | 通过本地硬件代理读医保卡/电子凭证并调 `2001` 查询人员信息 | 返回参保状态与余额 |
| `POST` | `/api/v1/integration/yb/reconcile` | 医保日结对账：前置校验当日无未决单据（`PENDING_YB`/`YB_TIMEOUT_UNKNOWN`/`RESETTLE_PENDING`）且 `int_yb_compensation_task` 未清零任务为 0（否则返回 `422 RECONCILE_BLOCKED_BY_PENDING_TX`）；按 `(yb_acct_date, yb_insutype, yb_clr_type, yb_clr_optins)` 分组统计调 `3201`/`3202` | 生成差异清单 |
| `POST` | `/api/v1/integration/yb/settlements/{settlementId}/verify-status` | 对处于 `YB_TIMEOUT_UNKNOWN` / `PENDING_YB` 状态的结算单核验结果：落账转 `SETTLED`（回写 `yb_setl_id`/`yb_setl_time`/`yb_acct_date` 并将关联 `RESERVED_PENDING_PAY` 发药单推进至 `PENDING`）；仅当 `NOW() > yb_log.created_at + 网关硬超时 + 30s` 冷却期后才允许判定 `FAILED`；若超时且本地无 `yb_setl_id`，改走国标 `2601` 冲正交易（传 `omsgid` 与 `oinfno`），冲正成功后转 `FAILED`（释放关联费用锁、取消 `RESERVED_PENDING_PAY` 发药单并释放原批次 `qty_reserved`） | 幂等键 + 乐观锁 |

#### 示例：`GET /api/v1/integration/lis/reports?patientId=1001&admissionId=9001`
```json
{
  "patientId": 1001,
  "reports": [
    {
      "lisBrxxId": "29353",
      "lisZhid": "1214",
      "specimenType": "血清",
      "deviceName": "迪瑞CS1200生化分析仪",
      "matchMode": "FALLBACK_PATIENT_WINDOW",
      "matchHint": "该报告由检验科手工建单（未回填住院申请单号），已按姓名与就诊时间窗口关联，请临床核对",
      "reviewedAt": "2026-11-13T17:30:09+08:00",
      "reviewerName": "张娟",
      "hasAbnormal": true,
      "items": [
        {
          "itemCode": "457",
          "name": "▲谷丙转氨酶",
          "abbr": "ALT",
          "value": "58.50",
          "flag": "↑",
          "unit": "U/L",
          "refRange": "5---40"
        }
      ]
    }
  ]
}
```

---

### 模块 7：核心病历文书、体温单与病案首页 `4101A`（`Emr` & `Integration`）

| 方法 | 路径 | 说明 | 幂等/锁 |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/v1/emr/documents` | 按 `encounterId` / `admissionId` / `docType` 查询文书列表 | — |
| `POST` | `/api/v1/emr/documents` | 新建病历文书（9 份核心文书通用，返回 `documentId`） | 幂等键 |
| `PUT` | `/api/v1/emr/documents/{documentId}` | 暂存/更新文书（生成 `emr_document_version`，`OP_NOTE` 同步刷新 `op_encounter` 主诉与主诊断） | 乐观锁 |
| `POST` | `/api/v1/emr/documents/{documentId}/sign` | 医生签名锁定（`DRAFT → SIGNED`，固化 `content_html` 打印快照） | 乐观锁 |
| `GET` | `/api/v1/emr/admissions/{admissionId}/vitals` | 查询住院患者体温单明细（读取 `ip_vital_signs` 绘制三测单曲线） | — |
| `PUT` | `/api/v1/emr/admissions/{admissionId}/vitals` | 录入/更新某日某时段体温单（写入 `ip_vital_signs`） | 乐观锁 |
| `POST` | `/api/v1/emr/admissions/{admissionId}/medical-record-home/auto-fill` | 自动从 `fin_charge_item.mr_fee_category` 汇总 24 项费用及 LIS 乙肝/丙肝/HIV 结果回填病案首页 | — |
| `POST` | `/api/v1/integration/yb/upload-4101a` | 基于已签名病案首页与出院结算单触发医保 `4101A` 结算清单上传 | 幂等键 |

---

## 三、本地硬件代理接口与安全约定（`127.0.0.1:18180`）

浏览器前端与本机轻量桌面托盘代理（**编译为 32 位 x86 C# 进程**，以兼容 `NationECCode.dll`、`SSSE32.dll`、`RdCard.dll` 等现有 32 位驱动）通信，统一采用 JSON 消息：
- `PRINT_RECEIPT` / `PRINT_INVOICE` / `PRINT_BARCODE` / `PRINT_WRISTBAND`：接收模板名与打印数据，静默调用本机指定 Windows 打印机并返回打印结果。
- `READ_ID_CARD` / `READ_YB_CARD`：驱动本机读卡器读取身份证/医保卡密文，回传给前端再提交至后端 `Integration` 适配器。

### 安全、并发与稳定性约束（必选）
1. **仅监听回环地址与严格 `Origin` 白名单**：代理服务只绑定 `127.0.0.1`（禁止 `0.0.0.0`），握手时严格校验 HTTP `Origin` 头必须在院内 HIS 域名白名单内，防止恶意网页通过跨站 WebSocket 劫持（CSWSH）静默读卡或打印。
2. **本地会话握手 Token 鉴权**：代理启动后生成本机随机配对 Token（或由后端签发短期本地调用凭证），前端每条敏感指令（读卡/打印）须携带有效 Token，未通过校验直接断开连接。
3. **读卡串行与患者防串**：代理进程内所有 32 位 DLL 调用统一进入单一 STA 线程队列并加全局命名 `Mutex`；每条读卡指令携带 `requestId` 与 `patientId`，响应原样回传，后端二次校验读出证件号与 `pat_patient` 一致，彻底杜绝多标签并发读错患者。
4. **打印幂等与纸质票号保护**：打印指令按 `jobId` 幂等；调用 Windows `GetJob` 最多轮询 `5` 秒探测明确 `PAPEROUT`/`ERROR` 状态（兼顾不回报状态的国产驱动，避免卡死界面）；预印纸质票据断纸/卡纸时原 `fin_invoice` 置 `VOIDED` 并分配新号重开（严禁复用作废号），重打仅递增 `printed_count` 并记审计。
5. **WSS 证书与浏览器 LNA 策略**：当院内 HIS 前端部署为 `https://` 时，代理须提供 `wss://localhost:18180`（或通过桌面壳 IPC 替代），由院内 CA 按机器签发有效期 `>= 5` 年证书，托盘启动自动检查剩余天数并提前告警；通过域控/脚本统一配置浏览器 `LocalNetworkAccessAllowedForUrls` 与根证书信任。
