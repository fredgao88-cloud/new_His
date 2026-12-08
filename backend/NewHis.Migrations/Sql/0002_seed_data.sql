-- ============================================================================
-- New HIS 开发环境初始种子数据（可重复执行 ON CONFLICT DO NOTHING）
-- 对齐本院 2026 生产实测主力科室（01中医科 + 消化内科）
-- ============================================================================

-- 1. 科室
INSERT INTO sys_dept (code, name, dept_type, pinyin_code) VALUES
('01', '01中医科', 'BOTH', 'ZYK'),
('02', '消化内科', 'BOTH', 'XHNK'),
('07', '07内镜室', 'TECH', 'NJS'),
('09', '09检验科', 'TECH', 'JYK'),
('10', '10彩超室', 'TECH', 'CCS'),
('20', '西药房', 'TECH', 'XYF'),
('21', '中药房', 'TECH', 'ZYF'),
('90', '收费室', 'ADMIN', 'SFS'),
('99', '信息科', 'ADMIN', 'XXK')
ON CONFLICT (code) DO NOTHING;

-- 2. 病区
INSERT INTO sys_ward (code, name, dept_id)
SELECT 'W01', '综合一病区', id FROM sys_dept WHERE code = '01'
ON CONFLICT (code) DO NOTHING;

INSERT INTO sys_ward (code, name, dept_id)
SELECT 'W02', '消化内科病区', id FROM sys_dept WHERE code = '02'
ON CONFLICT (code) DO NOTHING;

-- 3. 床位（每病区 10 张示例床位）
INSERT INTO sys_bed (ward_id, bed_no, bed_status)
SELECT w.id, LPAD(gs::text, 2, '0') || '床', 'VACANT'
FROM sys_ward w
CROSS JOIN generate_series(1, 10) AS gs
ON CONFLICT (ward_id, bed_no) DO NOTHING;

-- 4. 角色
INSERT INTO sys_role (code, name, permissions) VALUES
('ROLE_ADMIN', '系统管理员', '["*"]'::jsonb),
('ROLE_DOCTOR', '临床医生', '["op:consult","op:rx","op:admit_notice","ip:order","emr:write","emr:sign","lis:read"]'::jsonb),
('ROLE_NURSE', '病区护士', '["ip:enter_ward","ip:transfer_bed","ip:order_verify","ip:order_execute","ip:vitals","lis:read"]'::jsonb),
('ROLE_CASHIER', '挂号收费员', '["op:register","op:settle","op:refund","ip:admit","ip:deposit","ip:discharge_settle","yb:reconcile"]'::jsonb),
('ROLE_PHARMACY', '药房药师', '["pharmacy:dispense","pharmacy:return","inventory:read"]'::jsonb)
ON CONFLICT (code) DO NOTHING;

-- 5. 默认员工（管理员 + 临床/护理/收费/药房测试账号）
INSERT INTO sys_staff (staff_no, name, staff_type, title, dept_id, ward_id)
SELECT '0001', '系统管理员', 'ADMIN', '管理员', d.id, NULL FROM sys_dept d WHERE d.code = '99'
ON CONFLICT (staff_no) DO NOTHING;

INSERT INTO sys_staff (staff_no, name, staff_type, title, dept_id, ward_id)
SELECT '1001', '张中医', 'DOCTOR', '主治医师', d.id, w.id
FROM sys_dept d, sys_ward w WHERE d.code = '01' AND w.code = 'W01'
ON CONFLICT (staff_no) DO NOTHING;

INSERT INTO sys_staff (staff_no, name, staff_type, title, dept_id, ward_id)
SELECT '1002', '李消化', 'DOCTOR', '副主任医师', d.id, w.id
FROM sys_dept d, sys_ward w WHERE d.code = '02' AND w.code = 'W02'
ON CONFLICT (staff_no) DO NOTHING;

INSERT INTO sys_staff (staff_no, name, staff_type, title, dept_id, ward_id)
SELECT '2001', '韩雪敏', 'NURSE', '主管护师', d.id, w.id
FROM sys_dept d, sys_ward w WHERE d.code = '02' AND w.code = 'W02'
ON CONFLICT (staff_no) DO NOTHING;

INSERT INTO sys_staff (staff_no, name, staff_type, title, dept_id, ward_id)
SELECT '3001', '王收费', 'CASHIER', '收费员', d.id, NULL FROM sys_dept d WHERE d.code = '90'
ON CONFLICT (staff_no) DO NOTHING;

INSERT INTO sys_staff (staff_no, name, staff_type, title, dept_id, ward_id)
SELECT '4001', '赵药师', 'PHARMACIST', '主管药师', d.id, NULL FROM sys_dept d WHERE d.code = '20'
ON CONFLICT (staff_no) DO NOTHING;

-- 6. 系统参数（默认本科室共享待诊）
INSERT INTO sys_config (config_key, config_value, description) VALUES
('OP_WAITLIST_SCOPE', 'DEPT', '门诊待诊列表可见范围：DEPT(本科室共享) / DOCTOR_ONLY(仅本人)'),
('IP_DEPOSIT_OVERDRAFT_LIMIT', '500.00', '住院预交金默认允许欠费额度（元）'),
('YB_TESTMS_TIMEOUT_SECONDS', '30', '医保 TestMS 网关单次请求硬超时（秒）'),
('IDEMPOTENCY_LEASE_SECONDS', '60', '写接口幂等锁租约时长（秒），必须大于 TestMS 超时 + 15s')
ON CONFLICT (config_key) DO NOTHING;
