# 新 HIS 上线切换、并行核对与运维手册（V0.4）

## 1. 切换前必备检查清单（Go-Live Gate）

1. **自动化基准回归全绿**：在预生产环境执行 `tests/e2e/run-benchmark-regression.ps1`，全部断言 100% 通过。
2. **医保现网 4 项联调确认**：
   - [ ] `9001` 工号并行期隔离确认：验证同一操作员工号在新系统签到是否会踢掉旧 HIS 的 `sign_no`；如互踢，并行过渡期必须为新旧 HIS 分配独立操作员工号。
   - [ ] `2601` 冲正与 `5203` 结算查询在测试参保人上实测通过。
   - [ ] `3201/3202` 日结对账在测试环境跑通。
   - [ ] 窗口电脑部署 32 位 x86 本地硬件代理 `NewHis.HardwareAgent`（`127.0.0.1:18180`），P/Invoke 调通 `NationECCode.dll` / `SSSE32.dll` / `RdCard.dll` 及静默票据打印。
3. **生产配置脱敏隔离**：基于 `deploy/appsettings.Production.example.json` 配置环境变量或受保护密钥，关闭 `Integration:Yb:MockMode = false`，配置强随机 `Jwt:SecretKey`。
4. **旧库只读终版试迁移**：在切换窗口前 1 小时执行 `NewHis.LegacyMigrator` 同步最新字典、患者主索引，并于盘点冻结后导入最新期初库存，留存核对报告并签字。

---

## 2. 在院患者切换策略（老人老办法、新人新办法）

- **时间切分点（T0）**：例如某日 00:00 或 08:00。
- **T0 前已办理入院的在院患者（老人）**：继续在旧 HIS 完成后续医嘱执行、病历书写与出院医保结算，**严禁将半截医嘱或医保 `yb_mdtrt_id` 强行迁移至新 HIS**，杜绝双系统对同一患者双写。
- **T0 后新挂号/新入院患者（新人）**：全部进入新 HIS 完成全闭环。
- **并行过渡期 `3201` 医保总账合并对账**：在旧 HIS 最后一位老患者出院清零前，每日 `3201` 对账总金额 = 新库 `fin_settlement`（按 `yb_acct_date` 分组）+ 旧 HIS 当日只读结算汇总。

---

## 3. 日常备份、恢复与应急回退

### 3.1 自动备份
每日凌晨执行 `deploy/backup-db.ps1`（`pg_dump -Fc` + `pg_restore --list` 自动校验完整性，默认保留 14 天）。

### 3.2 快速恢复演练
```powershell
pg_restore -h 127.0.0.1 -p 5432 -U postgres -d newhis_restore --clean --if-exists backups/newhis_YYYYMMDD_HHMMSS.dump
```

### 3.3 切换回退原则
- 若切换当日发生阻断性故障（如医保网关持续超时或打印大面积不可用），立即停止新 HIS 新挂号/新入院入口；
- 已在新 HIS 产生的收费与发药记录按财务流水核对清单人工补录或冲正，**严禁直接覆盖或删除已生效财务流水与 `int_yb_transaction_log`**。
