import { useEffect, useState } from 'react';
import { Col, Progress, Row, Space, Table, Tag, Typography } from 'antd';
import { ProCard, StatisticCard } from '@ant-design/pro-components';
import {
  AccountBookOutlined,
  ApiOutlined,
  DatabaseOutlined,
  FileTextOutlined,
  MedicineBoxOutlined,
  SolutionOutlined,
  TeamOutlined,
  UserAddOutlined,
} from '@ant-design/icons';
import { apiFetch, DepartmentItem, hasAnyPermission, UserProfile, WardItem } from '../api/client';

const { Text, Title } = Typography;

interface DictSummary {
  deptCount: number;
  staffCount: number;
  drugCount: number;
  chargeItemCount: number;
  templateCount: number;
  ybMappingCount: number;
  patientCount: number;
  stockBatchCount: number;
}

interface DailySummary {
  date: string;
  summary: {
    chargeCount: number;
    grossChargeAmount: number;
    refundCount: number;
    refundAmount: number;
    netAmount: number;
  };
}

export default function DashboardView({
  user,
  departments,
  wards,
  onNavigate,
}: {
  user: UserProfile;
  departments: DepartmentItem[];
  wards: WardItem[];
  onNavigate: (key: string) => void;
}) {
  const [summary, setSummary] = useState<DictSummary | null>(null);
  const [daily, setDaily] = useState<DailySummary | null>(null);
  const [opCount, setOpCount] = useState(0);
  const [inWardCount, setInWardCount] = useState(0);

  useEffect(() => {
    void Promise.all([
      apiFetch<DictSummary>('/api/v1/dict/summary').then(setSummary),
      apiFetch<DailySummary>('/api/v1/billing/daily-summary').then(setDaily),
      apiFetch<{ items: unknown[] }>('/api/v1/outpatient/waitlist').then((r) => setOpCount(r.items.length)),
      apiFetch<Array<{ status: string }>>('/api/v1/inpatient/admissions').then((list) =>
        setInWardCount(list.filter((x) => x.status === 'IN_WARD' || x.status === 'DISCHARGE_ORDERED').length),
      ),
    ]).catch(() => {
      // ignore partial dashboard errors
    });
  }, []);

  const totalBeds = wards.reduce((s, w) => s + Number(w.totalBeds), 0);
  const vacantBeds = wards.reduce((s, w) => s + Number(w.vacantBeds), 0);
  const occupiedBeds = Math.max(0, totalBeds - vacantBeds);
  const occupancyPct = totalBeds > 0 ? Math.round((occupiedBeds / totalBeds) * 100) : 0;

  const quickTiles = [
    { key: 'op-reg', title: '门诊挂号', desc: '患者检索建档 · 0元号直退', icon: <UserAddOutlined />, bg: '#e0f2fe', color: '#0284c7', perms: ['op:register'] },
    { key: 'op-doc', title: '门诊医生站', desc: '一体化接诊 · 病历/处方/住院证', icon: <MedicineBoxOutlined />, bg: '#dcfce7', color: '#15803d', perms: ['op:consult', 'op:rx'] },
    { key: 'billing', title: '收费与药房', desc: 'FEFO两阶段预占 · 发退药日结', icon: <AccountBookOutlined />, bg: '#fef3c7', color: '#b45309', perms: ['op:settle', 'op:refund', 'pharmacy:dispense', 'pharmacy:return'] },
    { key: 'ip-nurse', title: '住院护士站', desc: '入区分床 · 医嘱审核与执行计费', icon: <TeamOutlined />, bg: '#f3e8ff', color: '#7e22ce', perms: ['ip:admit', 'ip:deposit', 'ip:enter_ward', 'ip:order_verify', 'ip:order_execute', 'ip:discharge_settle'] },
    { key: 'ip-doc', title: '住院医生站', desc: '长/临与成组医嘱 · 出院通知', icon: <SolutionOutlined />, bg: '#e0e7ff', color: '#4338ca', perms: ['ip:order'] },
    { key: 'emr', title: '病历与体温单', desc: '9份核心文书 · 三测单与4101A', icon: <FileTextOutlined />, bg: '#ffe4e6', color: '#be123c', perms: ['emr:write', 'emr:sign', 'ip:vitals'] },
    { key: 'integration', title: '医保/LIS适配', desc: 'TestMS 9001/2001/3201 · LIS', icon: <ApiOutlined />, bg: '#ccfbf1', color: '#0f766e', perms: ['yb:reconcile', 'lis:read'] },
    { key: 'master-data', title: '基础字典中心', desc: '药品/诊疗/组套/医保目录对照', icon: <DatabaseOutlined />, bg: '#f1f5f9', color: '#334155', perms: ['dict:manage', 'op:consult', 'ip:order', 'inventory:read'] },
    { key: 'rbac', title: '权限与审计管理', desc: '用户账号 · 角色权限矩阵 · 审计日志', icon: <TeamOutlined />, bg: '#fae8ff', color: '#a21caf', perms: ['rbac:manage'] },
  ].filter((t) => hasAnyPermission(user, t.perms));

  return (
    <Space direction="vertical" size={14} style={{ width: '100%' }}>
      {/* Welcome Banner */}
      <ProCard
        bordered
        style={{
          background: 'linear-gradient(105deg, #ffffff 0%, #f0f9ff 60%, #ecfeff 100%)',
          borderRadius: 10,
        }}
        bodyStyle={{ padding: '16px 20px' }}
      >
        <Row align="middle" justify="space-between">
          <Col>
            <Title level={4} style={{ margin: 0, color: '#0f172a' }}>
              欢迎回来，{user.displayName}
            </Title>
            <Space size={8} style={{ marginTop: 6 }}>
              <Tag color="blue">{user.deptName || '全院管理'}</Tag>
              <Tag color="cyan">工号 {user.staffNo}</Tag>
              {user.roles.map((r) => (
                <Tag key={r} color="geekblue">{r}</Tag>
              ))}
              <Text type="secondary" style={{ fontSize: 12 }}>
                新 HIS V0.4 模块化单体 · 01中医科 + 消化内科定向基线
              </Text>
            </Space>
          </Col>
          <Col>
            <Space size={24}>
              <div>
                <Text type="secondary" style={{ fontSize: 12 }}>患者主索引</Text>
                <div style={{ fontSize: 20, fontWeight: 700, color: '#0f6cbd' }}>
                  {summary?.patientCount?.toLocaleString() ?? '-'}
                </div>
              </div>
              <div>
                <Text type="secondary" style={{ fontSize: 12 }}>医保目录对照</Text>
                <div style={{ fontSize: 20, fontWeight: 700, color: '#0d9488' }}>
                  {summary?.ybMappingCount?.toLocaleString() ?? '-'}
                </div>
              </div>
            </Space>
          </Col>
        </Row>
      </ProCard>

      {/* KPI Row */}
      <StatisticCard.Group direction="row" bordered style={{ borderRadius: 10 }}>
        <StatisticCard
          statistic={{
            title: '今日门诊挂号',
            value: opCount,
            suffix: '人次',
            description: <Text type="secondary">含待诊/就诊中/已诊毕</Text>,
          }}
        />
        <StatisticCard.Divider />
        <StatisticCard
          statistic={{
            title: '当前在院患者',
            value: inWardCount,
            suffix: '人',
            description: <Text type="secondary">{`全院空床 ${vacantBeds} / ${totalBeds} 张`}</Text>,
          }}
        />
        <StatisticCard.Divider />
        <StatisticCard
          statistic={{
            title: '今日收费日结净额',
            value: daily?.summary.netAmount ?? 0,
            prefix: '¥',
            precision: 2,
            description: (
              <Text type="secondary">
                {`实收 ¥${Number(daily?.summary.grossChargeAmount ?? 0).toFixed(2)} · 退费 ¥${Number(daily?.summary.refundAmount ?? 0).toFixed(2)}`}
              </Text>
            ),
          }}
        />
        <StatisticCard.Divider />
        <StatisticCard
          statistic={{
            title: '药品与诊疗目录',
            value: (summary?.drugCount ?? 0) + (summary?.chargeItemCount ?? 0),
            suffix: '项',
            description: (
              <Text type="secondary">
                {`药品 ${summary?.drugCount ?? 0} · 诊疗 ${summary?.chargeItemCount ?? 0} · 库存 ${summary?.stockBatchCount ?? 0} 批`}
              </Text>
            ),
          }}
        />
      </StatisticCard.Group>

      {/* Quick Launch Clinical Modules */}
      <ProCard title="临床工作台快捷入口" bordered headerBordered style={{ borderRadius: 10 }}>
        <Row gutter={[12, 12]}>
          {quickTiles.map((t) => (
            <Col xs={24} sm={12} md={6} key={t.key}>
              <div className="his-quick-tile" onClick={() => onNavigate(t.key)}>
                <div className="his-quick-icon" style={{ background: t.bg, color: t.color }}>
                  {t.icon}
                </div>
                <div style={{ minWidth: 0 }}>
                  <div style={{ fontWeight: 600, fontSize: 14, color: '#0f172a' }}>{t.title}</div>
                  <Text type="secondary" ellipsis style={{ fontSize: 12, display: 'block' }}>
                    {t.desc}
                  </Text>
                </div>
              </div>
            </Col>
          ))}
        </Row>
      </ProCard>

      {/* Bottom: Ward Occupancy & Department List */}
      <Row gutter={14}>
        <Col xs={24} lg={10}>
          <ProCard title="病区床位使用概况" bordered headerBordered style={{ borderRadius: 10, height: '100%' }}>
            <Space direction="vertical" size={14} style={{ width: '100%' }}>
              <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
                <Text>全院病床使用率</Text>
                <Text strong>{occupancyPct}%（已占 {occupiedBeds} / 总 {totalBeds}）</Text>
              </div>
              <Progress percent={occupancyPct} strokeColor="#0f6cbd" trailColor="#e2e8f0" showInfo={false} />
              <Table
                size="small"
                rowKey="id"
                pagination={false}
                dataSource={wards}
                columns={[
                  { title: '病区', dataIndex: 'name' },
                  { title: '归属科室', dataIndex: 'deptName' },
                  {
                    title: '空床 / 总床',
                    width: 105,
                    render: (_, r) => (
                      <Tag color={Number(r.vacantBeds) > 0 ? 'green' : 'red'}>
                        {`${r.vacantBeds} / ${r.totalBeds}`}
                      </Tag>
                    ),
                  },
                ]}
              />
            </Space>
          </ProCard>
        </Col>
        <Col xs={24} lg={14}>
          <ProCard title={`启用科室一览（${departments.length}）`} bordered headerBordered style={{ borderRadius: 10 }}>
            <Table
              size="small"
              rowKey="id"
              pagination={{ pageSize: 6, showSizeChanger: false }}
              dataSource={departments}
              columns={[
                { title: '编码', dataIndex: 'code', width: 75 },
                { title: '科室名称', dataIndex: 'name' },
                {
                  title: '类型',
                  dataIndex: 'deptType',
                  width: 105,
                  render: (v: string) => <Tag color={v === 'BOTH' ? 'blue' : v === 'TECH' ? 'cyan' : 'default'}>{v}</Tag>,
                },
                { title: '拼音码', dataIndex: 'pinyinCode', width: 85 },
              ]}
            />
          </ProCard>
        </Col>
      </Row>
    </Space>
  );
}
