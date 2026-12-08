# 新 HIS 核心病历文书字段规范与医保 `TestMS` 接口对接文档（V0.4）

> 对应主文档：[new-his-development-guide.md](file:///c:/Users/27949/Desktop/yy/new-his-development-guide.md)（第 7.7 节 & 第 10.3 节，V0.4 基线）  
> 对应数据表：[database-schema-postgresql.md](file:///c:/Users/27949/Desktop/yy/docs/database-schema-postgresql.md)（`emr_document`, `emr_document_version`, `ip_vital_signs`, `int_yb_signin`, `int_yb_transaction_log`, `int_yb_compensation_task`）  
> 数据依据：本地旧 HIS 生产备份 `his` 库 2026 年真实非空字段实测 + 反编译 `TestMS-1.0-SNAPSHOT.jar` 源码（`SMController.java`）。

---

## 第一部分：本院 9 份在用核心病历文书字段规范

2026 年生产实测表明，本院（`01中医科` + `消化内科` 双主力）日常高频书写的临床文书集中在以下 **9 份**。新系统统一存入 `emr_document` + `emr_document_version`（结构化 `content_json` + 打印快照 `content_html`），**彻底砍掉旧表上百个从不填写的僵尸列**，同时完整保留中医特色字段（四诊、辨病辨证依据、中西医双诊断）和医保上传所需字段。

### 1. 门诊病历（`doc_type = 'OP_NOTE'`）
- **旧 HIS 来源**：`his_bl_mzbl`（总列 170 → 2026 实际使用 64 列；2026 书写 **`1,281`** 份）
- **核心保留字段**：
  - 患者与挂号上下文（自动带入，不手工重复填）：`regNo`, `mrn`, `name`, `gender`, `age`, `deptName`, `visitTime`
  - 临床病史：`chiefComplaint`（主诉 `zstext`）、`onsetTime`（发病时间 `fbsj`）、`presentIllness`（现病史 `blxbs`）、`pastHistory`（既往史 `bljws`）、`allergyHistory`（过敏史 `blgms`）
  - 检查与中医特色：`physicalExam`（体格检查 `bltgjc`）、`auxExam`（辅助检查 `fz_jc`）、`tcmFourDiag`（中医四诊 `zy_sz`）
  - 诊断与医保编码：`primaryDiagName`（临床诊断 `lczd`）、`diseInfoCode`（病种/诊断码 `disa_info_code`）、`sympCode`（症状码 `symp_code`）、`mdtrtRea`（就诊原因 `mdtrt_rea`）
  - 处理与签名：`treatmentPlan`（处理/处置 `jscz`）、`doctorName`（`ysname`）、`signedAt`
- **数据主从写规范**：`emr_document`（`doc_type = 'OP_NOTE'`）为门诊病历唯一权威文书源（含版本与签名快照）；每次通过模块 7 保存或签名时，后端在同一数据库事务内将 `chiefComplaint`、`presentIllness`、`physicalExam`、`primaryDiagCode`、`primaryDiagName` 同步回写至 `op_encounter`，专供待诊列表、患者摘要与统计查询，严禁两处独立编辑。

### 2. 入院通知单 / 住院证（`doc_type = 'ADMIT_NOTICE'`，同时落 `ip_admission_notice`）
- **旧 HIS 来源**：`his_bl_rytzd`（总列 39 → 2026 实际使用 29 列；2026 开具 **`553`** 份，与当年 553 例住院一一对应）
- **核心保留字段**：
  - 关联标识：`mzlsh`（门诊号）、`zylsh`（办理住院后回写住院号）、`mrn`（病历号 `blh`）
  - 患者与联系人：`name`, `gender`, `age`, `idCardNo`（`sfz`）, `phone`（`lxdh`）, `address`（`xzz`）, `contactName`（`lxr`）, `contactPhone`（`lxrlxdh`）
  - 入院信息：`feeType`（费别 `fbname`）、`targetDeptName`（申请科室 `ksname`）、`admitWay`（入院方式 `ryfsname`）、`outpatientDiag`（门诊诊断 `mzzd` / `jbbm` / `jbname`）
  - 签审信息：`issuedBy`（门诊医师 `mzdfname`）、`issuedAt`（`sqrq`）、`admitReviewed`（住院审核 `iszysh`）

### 3. 入院记录（`doc_type = 'ADMIT_RECORD'`）
- **旧 HIS 来源**：`his_bl_btszhzybl_main` + `his_bl_btszhzybl_tgjc`（主表 97 列 → 2026 实际使用 29 列；2026 书写 **`519`** 份）
- **核心保留字段**：
  - 病史来源：`narrator`（病史陈述者 `bsxsz`）、`reliability`（可靠程度 `kkcd`）、`patientConfirmSign`（病史确认签字 `bsqrqz`）
  - 核心病史：`chiefComplaint`（`zstext`）、`presentIllness`（`xbs`）、`pastHistory`（`jws`）、`allergyHistory`（`gms`）、`personalHistory`（`grs`）、`menstrualMaritalHistory`（`yjhys`）、`familyHistory`（`zjs`）
  - 体格检查与专科检查：结构化体征（T/P/R/BP）+ 专科查体文本（对接 `his_bl_btszhzybl_tgjc`）
  - 签名时间：`recordedAt`（`jlrq`）、`doctorName`（`czryname`）

### 4. 首次病程记录（`doc_type = 'FIRST_COURSE'`）
- **旧 HIS 来源**：`his_bl_scbcjl`（总列 37 → 2026 实际使用 24 列；2026 书写 **`418`** 份）
- **核心保留字段**：
  - 病例特点：`featurePresentIllness`（`bltdxbs`）、`featurePastHistory`（`jws`）、`featurePhysicalExam`（`bltdtgjc`）、`featureAuxExam`（`bltdfzjc`）
  - **中西医诊断依据**：`tcmDiagBasis`（中医辨病辨证依据 `bbbzyj`）、`westDiagBasis`（西医诊断依据 `xyzdyj`）
  - 诊断与计划：`preliminaryDiag`（初步诊断 `cbzd`）、`differentialDiag`（鉴别诊断 `jbzd`）、`treatmentPlan`（诊疗计划 `zljh`）
  - 医师信息：`doctorName`（`ysname`）、`doctorTitle`（`yszcname`）、`recordedAt`（`jlrq`）

### 5. 日常病程记录（`doc_type = 'DAILY_COURSE'`）
- **旧 HIS 来源**：`his_bl_rcbcjl`（总列 18 → 2026 实际使用 16 列；2026 书写 **`2,171`** 份）
- **核心保留字段**：
  - `recordedAt`（病程时间 `rcbcrq`）、`content`（病程正文 `rcbctext`，支持引用最新 LIS 检验异常值）、`conditionOutcome`（病情转归 `bq_zg`）、`doctorName`（`rcbcysname`）、`doctorTitle`（`yszcname`）

### 6. 出院记录（`doc_type = 'DISCHARGE_SUMMARY'`）
- **旧 HIS 来源**：`his_bl_cyjlnew`（总列 30 → 2026 实际使用 29 列；2026 书写 **`307`** 份）
- **核心保留字段**：
  - 住院周期：`admittedAt`（`ghrq`）、`dischargedAt`（`sqcyrq`）、`lengthOfStay`（住院天数 `zyts`）
  - **中西医三阶段诊断**：门诊诊断（中医 `zmymzzd` / 西医 `xymzzd`）、入院诊断（中医 `zmyryzd` / 西医 `xyryzd`）、出院诊断（中医 `zycyzd` / 西医 `xycyzd`）
  - 诊疗与随访：`admitCondition`（入院情况 `ryqk`）、`treatmentCourse`（诊疗经过 `zljg`）、`dischargeCondition`（出院情况 `cyqk`）、`dischargeOrders`（出院医嘱 `cyyz`）、`followUpTime`（复诊时间 `fzsj`）
  - 签名：`attendingDoctor`（主治 `zzysname`）、`residentDoctor`（住院医师 `zyysname`）

### 7. 入院医患沟通记录（`doc_type = 'COMM_RECORD'`）
- **旧 HIS 来源**：`his_bl_ryyhgtjl`（12 列全在用；2026 书写 **`1,399`** 份）
- **核心保留字段**：
  - `content`（沟通记录内容 `rygtjld`，支持按中医科/消化内科胃肠镜预置模板）、`communicatedAt`（`cjgtsj`）、`doctorSign`（`cjgtysqz`）、`recorderName`（`czyname`）

### 8. 体温单（独立时序表 `ip_vital_signs`，不塞入 `emr_document` JSONB）
- **旧 HIS 来源**：`his_bl_twb`（总列 79 → 2026 实际使用 34 列；2026 记录 **`3,980`** 条）
- **存储与核心字段**：直接落独立时序明细表 `ip_vital_signs`（按 `(admission_id, record_date, time_slot)` 唯一约束，支持高频录入与三测单折线图绘制）：
  - 日期维度：`record_date`（`rq`）、`hosp_day`（住院天数 `zyts`）
  - 每日 4 时段（`10:00 / 14:00 / 18:00 / 22:00`）+ `DAILY`：体温 `temperature`（`tw10~22`）、脉搏 `pulse`（`mb10~22`）、呼吸 `respiration`（`hx10~22`）
  - 血压与出入量：收缩压 `bp_systolic` / 舒张压 `bp_diastolic`、大便次数 `stool_count`（`db`）、尿量 `urine_ml`（`nl1`）、身高 `height_cm`（`sg`）、体重 `weight_kg`（`tz`）、记录护士 `recorded_by`

### 9. 住院病案首页（`doc_type = 'MEDICAL_RECORD_HOME'`，兼作医保 `4101A` 结算清单数据源）
- **旧 HIS 来源**：`his_bl_sy`（总列 980 → 2026 实际使用约 200 列；2026 填报 **`521`** 份）
- **核心分组字段（按国家中医病案首页标准结构化）**：
  1. **患者与医保身份**：医疗付款方式 `ylzffs`、健康卡号 `jkkh`、住院次数 `zycs`、病案号 `blh`、姓名/性别/出生/民族/婚姻/职业/身份证/现住址/户口/工作单位/联系人；
  2. **入出院与科室**：入院途径 `rytj`、入出院时间与科别/病房、实际住院天数 `zyts`、离院方式 `lyfsname`、31 天再住院计划 `jh31tzy`；
  3. **中西医诊断与病证**：门急诊中西医诊断、出院中医主病/主证（`zyzhmc1~2`, `zyzhbm1~2`）及西医主/次诊断（`xycyzd1~4`, `xycyzd1bm~4bm` + 入院病情）、病理诊断与病理号（`blzdname`, `blzdbm`, `blzdblh`，消化内科胃肠镜活检必填）；
  4. **内镜操作/手术栏**：操作编码/日期/级别/名称/术者（`ssbm1~3`, `ssrq1~3`, `ssmc1~3`, `ssjczyssz1~3`）；
  5. **质控与传染病**：过敏药物 `ywgmname`、乙肝/丙肝/HIV 标志（`HBsAg`, `HCV-Ab`, `HIV-Ab`，可直接从 LIS 报告自动带入！）、二级/三级护理天数（`ejhlts`, `sjhlts`）、科主任/主任/主治/住院医师/责任护士签名；
  6. **24 项标准费用汇总**（从 `fin_charge_item` 自动汇总，禁止手工手算）：总费用 `zfy`、自付 `zfje`、一般医疗服务/治疗操作/护理、病理/实验室/影像/临床诊断、非手术治疗、康复、中医诊断/中医治疗/中医外治/针灸/推拿、西药/抗菌药、中成药、中草药、检查/治疗用一次性耗材等。上游字典 `dict_drug` 与 `dict_charge_item` 须完整维护 `mr_fee_category`，生成 `fin_charge_item` 时自动带出并固化，确保病案首页自动汇总与 `4101A` 结算清单费用分类 100% 一致。

---

## 第二部分：医保 `TestMS` 服务接口与核心交易码规范

### 1. 现网 `TestMS-1.0-SNAPSHOT.jar` 真实接口清单（反编译确认）

`TestMS` 是医院本地部署的 Spring Boot 医保/互认转发网关（Controller 路径前缀 `/index/index`），新 HIS 的 `YbAdapter` 直接复用该服务，无需在 .NET Core 中重写国密 SM2/SM4 加密和本地证书逻辑：

| 序号 | 方法与路径 | 业务用途 | 请求体核心字段 | 响应结构 |
| :--- | :--- | :--- | :--- | :--- |
| 1 | `POST /index/index/forwardYb` | **国家医保标准交易通用转发**（最核心） | `{ "url": "<医保网关地址>", "data": { <医保标准JSON报文> } }` | `{ "status": 200, "message": "请求成功", "data": { <医保返回JSON> } }` |
| 2 | `POST /index/index/dzcf` | 电子处方流转报文加密加签 | `{ "data": {...}, "appId", "appSecret", "privateKey", "publicKey" }` | `{ "status": 200, "input": { <加密后JSON> } }` |
| 3 | `POST /index/index/dzcfTest` | 电子处方流转自动拼装标准头并直连平台 | `{ "infno", "insuplcAdmdvs", "data": {...} }` | `{ "status": 200, "data": { <平台响应> } }` |
| 4 | `POST /index/index/forwardHr` | 检查检验结果互认（`jyjchr`）转发代理 | `{ "url", "method": "get/post/delete", "token", "data_type", "data": {...} }` | `{ "status": 200, "data": { <互认平台响应> } }` |

### 2. 国家医保标准报文公共头（通过 `/index/index/forwardYb` 透传）

> [!IMPORTANT]
> **敏感环境信息配置化与外审脱敏约定（对齐主文档 11.2 节）**：下文中的定点机构编码（`H15020301133`）、医院名称及院内 IP（`192.168.20.2` / `192.168.20.3` / `192.168.20.17`）仅作为现网联调参考样例；工程编码时必须全部收口至环境变量或受保护的密钥配置中心，严禁硬编码进入源码仓库或日志输出。将文档提交外部第三方模型或外部协作人员评审前，建议按医院信息安全要求视情替换为占位符（如 `{{FIXMEDINS_CODE}}`、`{{TESTMS_HOST}}`）。

- **实测已验证地址**：
  - 院内 `TestMS` 通用转发地址：`http://192.168.20.2:8079/index/index/forwardYb`
  - 电子处方流转直连地址：`http://192.168.20.2:8079/index/index/dzcfTest`
  - 内蒙古医保平台目标地址（填入 `forwardYb` 的 `url` 字段）：`http://tyjk.nm.hsip.gov.cn:8090/uif-hsaf-med-api/api/medical/service`
  - 院内医保电子凭证本地查询地址：`http://elv.nm.hsip.gov.cn:8081/localcfc/api/hsecfc/localQrCodeQuery`

每次医保交易必须由新 HIS `YbAdapter` 组装标准公共头并落库 `int_yb_transaction_log`：

```json
{
  "infno": "2207",
  "msgid": "H15020301133<yyyyMMddHHmmss><4位流水>",
  "mdtrtarea_admvs": "150203",
  "insuplc_admdvs": "150203",
  "recer_sys_code": "MBS_LOCAL",
  "dev_no": "",
  "dev_safe_info": "",
  "cainfo": "",
  "signtype": "",
  "infver": "V1.0",
  "opter_type": "1",
  "opter": "<当前操作员工号>",
  "opter_name": "<当前操作员姓名>",
  "inf_time": "2026-12-08 14:00:00",
  "fixmedins_code": "H15020301133",
  "fixmedins_name": "包头云康中医医院",
  "sign_no": "<当日签到流水号9001>",
  "input": { }
}
```

### 3. 本院 2026 高频必接医保交易码清单（按旧 HIS 实测优先级）

鉴于本院 **住院 98.9%、门诊 82.0% 为医保患者**，首期必须完整打通以下交易链：

| 交易码 (`infno`) | 交易名称 | 旧 HIS 对应表（2026 实测） | 新 HIS 触发时机与幂等/补偿要求 |
| :--- | :--- | :--- | :--- |
| `9001` / `9002` | 签到 / 签退 | 系统启动 | 按操作员维度每日首次医保交易前自动签到，落库 `int_yb_signin`；支持同日签退（`SIGNED_OUT`）后重新签到（局部唯一索引保障当日仅有一条 `SIGNED_IN`）；**跨午夜规则**：发起交易时若当前有效签到 `sign_date <> CURRENT_DATE`，自动先调 `9002` 签退旧号再调 `9001` 重签，跨 0 点在途交易继续沿用原 `msgid` 绑定的旧 `sign_no` |
| `1101` / `2001` | 人员基本信息 / 待遇检查 | `his_ybjk_2001` | 挂号或入院登记读卡后调用，回写 `pat_patient.yb_psn_no` / `yb_insutype` / `yb_insuplc_admdvs` |
| `2201` ~ `2208` | 门诊挂号/就诊/明细上传/预结算(`2206`)/结算(`2207`)/撤销(`2208`) | `his_btyb_cfmain` (12,016)、`his_btyb_mzjzyjs_fh_jsjjfxxx` | 挂号落 `op_registration.yb_mdtrt_id`；收费试算调 `2206`、结算调 `2207`；**部分退费须走 `2208` 全退后重结剩余项** |
| `2401` ~ `2405` | 住院办理/信息变更/出院办理及撤销 | `his_gh` 医保字段、`his_ZY_CYDJXX` (418) | 住院登记调 `2401` 落 `ip_admission.yb_mdtrt_id`，出院登记调 `2402` |
| `2301` ~ `2305` | 住院费用明细上传(`2301`)/明细撤销(`2302`)/预结算(`2303`)/结算(`2304`)/撤销(`2305`) | `his_btyb_cfmain_mx`、`his_zycjszffs` | 明细上传记录 `fin_charge_item.yb_feedetl_sn` / `yb_chrg_bchno`；已上传住院费用发生退药/红冲后须走 `2301` 负数上传或 `2302` 撤销同步医保明细，**`2303` 预结算前强制校验所有住院正负费用 `yb_upload_status = 'UPLOADED'`**；出院结算调 `2303 → 2304`，撤销调 `2305` |
| `2601` | 冲正交易 | 异常补偿 | 超时/未知状态且本地无 `yb_setl_id` 时的**强制冲正接口**，入参携带原 `omsgid` 与 `oinfno`（`2207`/`2304`），冲正成功方可转 `FAILED` 释放费用与库存 |
| `4101A` | 医疗保障基金结算清单上传 | `his_ybjk_4101A_setlinfo` (505) | 住院出院结算且病案首页（`his_bl_sy`）完善后一键生成并上传 |
| `4502` | 临床检查检验报告信息上传 | `his_ybjk_4502_iteminfo` (3,414) | 从 LIS 适配器同步检验报告后，按需组装 `4502` 上传 |
| `3201` / `3202` | 医药机构费用对总账 / 对明细账 | `his_ybjk_3202_dzxz` (978) | 每日日结调用：严格按医保返回的 `setl_time` 提取 `yb_acct_date` 归集对账日（撤销单按撤销当日负数计入），按 `(yb_insutype, yb_clr_type, yb_clr_optins)` 分组核对；**前置校验当日在途单与 `int_yb_compensation_task` 全部清零**，差异自动标红 |
| `5203` | 结算信息查询 | `his_ybjk_5203_data` | 已知 `setl_id` 时的结算核验接口；若超时且无 `setl_id`，改走 `2601` 冲正交易，严禁盲目重复结算 |

### 4. `YbAdapter` 异常处理与防重铁律
1. **超时必查证与 `2601` 冲正**：`2207`（门诊结算）或 `2304`（住院结算）调用 `TestMS` 超时时，前端不得直接重新发起新结算，且必须等待 `created_at + 网关硬超时 + 30s` 冷却期后方可判定失败；超时且无 `yb_setl_id` 时走国标 `2601` 冲正交易（传 `omsgid`、`oinfno`），防止“患者扣两次医保”。
2. **本地事务与医保解耦（四步状态机 + 响应先行落库闭环）**：
   - **步骤 1（本地事务 1：原子锁费用防双结 + 库存预占）**：先执行患者级根锁，再以 `UPDATE fin_charge_item SET settlement_id = @newId WHERE id = ANY(@ids) AND settlement_id IS NULL` 原子锁定费用（影响行数不等于 `@ids` 长度即整单回滚，防止两名收费员用不同幂等键同时结同一批费用）；库存预占按主文档 7.6.2 节两步法（先 `inv_stock_batch.id ASC FOR UPDATE` 锁全候选批次，再内存按效期分配）累加 `qty_reserved += qty` 并生成 `status = 'RESERVED_PENDING_PAY'` 的 `inv_dispense`（绑定 `settlement_id`，药房待发药队列屏蔽）；同时插入 `fin_settlement`（`status = 'PENDING_YB'`，`settle_type = 'CHARGE'`）并预写入本次请求报文与 `msgid` 至 `int_yb_transaction_log`，提交本地事务。
   - **步骤 2（事务外调用 `TestMS`）**：携已落库的 `msgid` 发起 `2207`（门诊结算）或 `2304`（住院结算）调用。
   - **步骤 2.5（响应先行落库）**：收到 `TestMS` 响应后，立刻用独立短事务（autocommit）将 `response_payload` 与 `yb_setl_id` 写入 `int_yb_transaction_log`，防止后续业务事务 2 崩溃丢失 `setl_id`。
   - **步骤 3（收到成功响应：本地事务 2 CAS 提交）**：执行 `UPDATE fin_settlement SET status = 'SETTLED', yb_setl_id = @setlId, yb_setl_time = @t, yb_acct_date = @d, yb_insutype = @ins, yb_clr_type = @clr, yb_clr_optins = @optins WHERE id = @id AND status IN ('PENDING_YB', 'YB_TIMEOUT_UNKNOWN')`、写入 `fin_payment`，并将关联 `inv_dispense.status` 从 `RESERVED_PENDING_PAY` 推进为 `PENDING` 正式进入药房待发药队列。若 CAS 影响 `0` 行（已被并发超时处理）或本地事务 2 发生极端提交异常，系统立即向 `int_yb_compensation_task` 写入 `REVERSAL_PENDING` 冲正任务，由自动冲正或人工介入清零。
   - **步骤 4（冷却期 + `2601` 冲正 + 完整释锁）**：若发生网络超时或 HTTP 502/504，将 `fin_settlement` 置为 `YB_TIMEOUT_UNKNOWN` 并保持费用与库存预占锁定；超过 `created_at + 网关硬超时 + 30s` 冷却期后，若本地无 `yb_setl_id` 则调 `2601` 冲正（传 `omsgid` 与 `oinfno`）。明确失败或 `2601` 冲正确认转 `FAILED` 时，在同一事务内执行 `UPDATE fin_charge_item SET settlement_id = NULL WHERE settlement_id = @id` 解除费用锁，**同时将关联 `inv_dispense` 置为 `CANCELLED` 并按原批次原子释放 `inv_stock_batch.qty_reserved -= qty`**。
3. **全报文留痕**：所有经 `TestMS` 发出的请求与返回原文完整写入 `int_yb_transaction_log`，保留原始 `msgid` 与 `infno`，满足医保飞检与日结对账要求。
4. **医保部分退费严禁直冲（两段式可恢复全退重结）**：医保结算单不支持部分红冲；发生部分退费时必须走 `YB_CANCEL_AND_RESETTLE`，拆分为两个可独立持久化的子阶段，严禁黑盒耦合：
   - **子阶段 A（整单撤销 `2208`/`2305` 四步法）**：`2208`/`2305` 同样按四步法先落 `FULL_REFUND` 单（`PENDING_YB`）与 `msgid` 再调外部接口；成功后立即提交本地事务——将原 `fin_settlement` 置为 `REFUNDED`、`FULL_REFUND` 单转 `SETTLED`；对拟退项目生成负向红冲 `fin_charge_item`（未发药同步释放预占库存）；对剩余有效项目生成新的 `fin_charge_item`（标记 `resettle_from_id`），并**预建唯一一条 `settle_type = 'RESETTLE'`、`status = 'RESETTLE_PENDING'` 的重结单（受 `uq_fin_settle_resettle_active` 保护）**，将新费用 `settlement_id` 绑定至该重结单；对剩余有效项关联的发药单先 `SELECT ... FOR UPDATE` 核对状态——仍为 `PENDING` 的改回 `RESERVED_PENDING_PAY` 并改绑 `settlement_id` 至新重结行，已 `COMPLETED`（药房已发药）的保持 `COMPLETED` 仅改绑 `settlement_id`。
   - **子阶段 B（剩余项目重结 `2204`/`2206`/`2207` 或 `2304`）**：直接对已预建的 `RESETTLE_PENDING` 行执行 `UPDATE ... SET status = 'PENDING_YB' WHERE id = @id AND status = 'RESETTLE_PENDING'`（CAS 流转，**严禁再新建重结行，且跳过库存二次 FEFO 预占**）并调用医保重结；成功后推进至 `SETTLED` 并将 `RESERVED_PENDING_PAY` 发药单推进至 `PENDING`。
   - **半程失败恢复铁律**：若子阶段 B 失败，将重结单**回退至 `RESETTLE_PENDING` 保持锁定（不转 `FAILED`）**；若超时则转 `YB_TIMEOUT_UNKNOWN`。**严禁回滚子阶段 A，也严禁再次调用 `2208`/`2305`**；接口明确返回 `502/504 YB_RESETTLE_INCOMPLETE` 并携带重结单信息，收费员调用 `verify-status`（超时未知时）、`POST /api/v1/billing/settlements/{origSettlementId}/resume-resettle` 续办重结，或由人工调用 `POST /api/v1/billing/settlements/{settlementId}/abandon-resettle`（转终态 `ABANDONED` 并释放剩余预占库存或转自费另结）完成闭环。

### 5. 编码前医保前置验证清单（POC，必做）
在进入核心业务编码前，必须先用 1～2 天在医院现网完成以下 6 项验证（**前置铁律**：涉及写操作与资金变动的 `2207`/`2601`/`3202` 联调必须向医保局/接口方获取**测试环境或专用测试参保人**，严禁在生产平台使用真实参保人进行扣款测试）：
1. **✅ 已通过（2026-12-08 实测）——医保专线连通验证**：从医院内网中转机 `yyserver`（`192.168.20.17`）调用现网 `TestMS`（`http://192.168.20.2:8079/index/index/forwardYb`）转发至内蒙古医保平台，实测全链路跑通 **`9001` 签到 → `1101` 按身份证（`mdtrt_cert_type = "02"`）只读查询参保人 → `9002` 签退**，三步均返回 `infcode = "0"`，单次往返耗时约 `200 ms`，证明新 HIS 后端可直接无缝复用 `TestMS` 网关。
2. **⏳ 待测——本地 32 位读卡 DLL 验证**：在收费窗口电脑上，用 32 位 x86 C# 硬件代理原型通过 P/Invoke 调通 `NationECCode.dll`（扫医保电子凭证）及内蒙古社保卡读卡 DLL（`SSSE32.dll` / `MT_NMSSSE32.dll` / `dc_nmg_sse.dll`），确认可正确读取 `ecToken` 与社保卡号。
3. **⏳ 待确认——医保局政策口径确认（上线前阻塞）**：向医院医保科确认“沿用现有定点机构编码（`H15020301133`）、`TestMS` 网关和国家医保标准报文更换院内 HIS 前端”是否需要向包头医保局重新履行软件备案验收。
4. **⏳ 待测——`2601` 冲正与 `5203` 查证报文实测**：在测试环境通过 `yyserver` + `TestMS` 实测内蒙古医保平台 `2601` 冲正交易（传 `omsgid`/`oinfno`）与 `5203` 结算查询的真实入参和返回报文规范。
5. **⏳ 待测——`3202` 明细对账与 `9101` 文件透传实测**：实测 `3202` 明细对账在内蒙古平台是否强依赖前置 `9101` 文件上传，以及现网 `TestMS` 是否支持透传文件上传/下载交易。
6. **⏳ 待测——新旧并行期 `9001` 签到隔离验证**：实测同一操作员工号在新系统调用 `9001` 签到后是否导致旧 HIS 正在使用的 `sign_no` 失效；若互踢，切换并行期必须为新旧 HIS 分配独立操作员工号，且 `3201` 总账按新旧库合并核对。
