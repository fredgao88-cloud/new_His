import { useEffect, useState } from 'react';
import {
  Alert,
  Button,
  Card,
  Input,
  Space,
  Table,
  Tabs,
  Tag,
  Typography,
  message,
} from 'antd';
import { ApiOutlined, ReloadOutlined, SafetyCertificateOutlined } from '@ant-design/icons';
import { apiFetch } from '../api/client';

const { Text } = Typography;

interface YbTxRow {
  id: number;
  infno: string;
  msgid: string;
  patientId: number | null;
  settlementId: number | null;
  status: string;
  errorMessage: string | null;
  createdAt: string;
}

interface LabReport {
  id: number;
  lisBrxxId: string;
  matchMode: string;
  matchHint: string | null;
  specimenType: string | null;
  deviceName: string | null;
  reviewerName: string | null;
  hasAbnormal: boolean;
  items: Array<{
    itemCode: string;
    name: string;
    abbr: string;
    value: string;
    flag: string;
    unit: string;
    refRange: string;
  }>;
}

export default function IntegrationView() {
  const [txLogs, setTxLogs] = useState<YbTxRow[]>([]);
  const [signInfo, setSignInfo] = useState<string | null>(null);
  const [certNo, setCertNo] = useState('15020319800101001X');
  const [patientIdInput, setPatientIdInput] = useState('2488');
  const [labReports, setLabReports] = useState<LabReport[]>([]);
  const [labWarning, setLabWarning] = useState<string | null>(null);
  const [agentStatus, setAgentStatus] = useState<string>('未检测');

  const loadTxLogs = async () => {
    setTxLogs(await apiFetch<YbTxRow[]>('/api/v1/integration/yb/transactions'));
  };

  const checkAgent = async () => {
    try {
      const res = await fetch('http://127.0.0.1:18180/status');
      if (res.ok) {
        const data = (await res.json()) as { arch: string; port: number };
        setAgentStatus(`已连接 (${data.arch}, 127.0.0.1:${data.port})`);
      } else {
        setAgentStatus(`异常 HTTP ${res.status}`);
      }
    } catch {
      setAgentStatus('本地硬件代理未启动 (127.0.0.1:18180)');
    }
  };

  useEffect(() => {
    void loadTxLogs();
    void checkAgent();
  }, []);

  const handleYbSignIn = async () => {
    try {
      const res = await apiFetch<{ signNo: string; signDate: string }>('/api/v1/integration/yb/signin', {
        method: 'POST',
      });
      setSignInfo(`已签到：${res.signNo} (${res.signDate})`);
      message.success('医保 9001 签到成功');
      await loadTxLogs();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '签到失败');
    }
  };

  const handleYbReadCard = async () => {
    try {
      const res = await apiFetch<{ psnNo: string; insutype: string; balance: number }>(
        '/api/v1/integration/yb/read-card',
        {
          method: 'POST',
          body: JSON.stringify({
            patientId: Number(patientIdInput) || null,
            mdtrtCertType: '02',
            mdtrtCertNo: certNo,
            requestId: crypto.randomUUID(),
          }),
        },
      );
      message.success(`读卡成功：人员编号 ${res.psnNo}，险种 ${res.insutype}，余额 ¥${res.balance}`);
      await loadTxLogs();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '读卡失败');
    }
  };

  const handleYbReconcile = async () => {
    try {
      const res = await apiFetch<{ acctDate: string; groupCount: number }>('/api/v1/integration/yb/reconcile', {
        method: 'POST',
        body: JSON.stringify({}),
      });
      message.success(`3201/3202 对账完成：${res.acctDate}，核对分组 ${res.groupCount} 组`);
      await loadTxLogs();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '对账被阻断或失败');
    }
  };

  const handleLoadLis = async (refresh = false) => {
    try {
      const pid = Number(patientIdInput) || 2488;
      const res = await apiFetch<{ warning: string | null; reports: LabReport[] }>(
        `/api/v1/integration/lis/reports?patientId=${pid}&refresh=${refresh}`,
      );
      setLabWarning(res.warning);
      setLabReports(res.reports);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '查询 LIS 报告失败');
    }
  };

  return (
    <Space direction="vertical" size={12} style={{ width: '100%' }}>
      <Alert
        type="info"
        showIcon
        icon={<ApiOutlined />}
        message={
          <Space size={16}>
            <Text strong>32 位本地硬件代理（127.0.0.1:18180）：{agentStatus}</Text>
            <Button size="small" onClick={() => void checkAgent()}>
              重新探测
            </Button>
          </Space>
        }
      />

      <Card size="small">
        <Tabs
          items={[
            {
              key: 'yb',
              label: (
                <span>
                  <SafetyCertificateOutlined /> 医保 TestMS 适配与交易流水
                </span>
              ),
              children: (
                <Space direction="vertical" size={10} style={{ width: '100%' }}>
                  <Space wrap>
                    <Button type="primary" onClick={() => void handleYbSignIn()}>
                      9001 操作员签到
                    </Button>
                    <Input
                      style={{ width: 100 }}
                      value={patientIdInput}
                      onChange={(e) => setPatientIdInput(e.target.value)}
                      addonBefore="患者ID"
                    />
                    <Input
                      style={{ width: 220 }}
                      value={certNo}
                      onChange={(e) => setCertNo(e.target.value)}
                      placeholder="身份证/医保凭证号"
                    />
                    <Button onClick={() => void handleYbReadCard()}>1101/2001 读卡查询</Button>
                    <Button onClick={() => void handleYbReconcile()}>3201/3202 日结对账</Button>
                    <Button icon={<ReloadOutlined />} onClick={() => void loadTxLogs()}>
                      刷新流水
                    </Button>
                    {signInfo && <Tag color="green">{signInfo}</Tag>}
                  </Space>

                  <Table
                    size="small"
                    rowKey="id"
                    pagination={false}
                    dataSource={txLogs}
                    columns={[
                      { title: 'ID', dataIndex: 'id', width: 65 },
                      { title: '交易号', dataIndex: 'infno', width: 85, render: (v: string) => <Tag color="blue">{v}</Tag> },
                      { title: '报文流水号 (msgid)', dataIndex: 'msgid', width: 260 },
                      { title: '患者ID', dataIndex: 'patientId', width: 80 },
                      { title: '结算ID', dataIndex: 'settlementId', width: 80 },
                      {
                        title: '状态',
                        dataIndex: 'status',
                        width: 100,
                        render: (v: string) => <Tag color={v === 'SUCCESS' ? 'green' : v === 'TIMEOUT' ? 'orange' : 'red'}>{v}</Tag>,
                      },
                      { title: '错误信息', dataIndex: 'errorMessage' },
                    ]}
                  />
                </Space>
              ),
            },
            {
              key: 'lis',
              label: 'LIS 检验报告（两级匹配）',
              children: (
                <Space direction="vertical" size={10} style={{ width: '100%' }}>
                  <Space>
                    <Input
                      style={{ width: 140 }}
                      value={patientIdInput}
                      onChange={(e) => setPatientIdInput(e.target.value)}
                      addonBefore="患者ID"
                    />
                    <Button type="primary" onClick={() => void handleLoadLis(false)}>
                      查询检验报告
                    </Button>
                    <Button onClick={() => void handleLoadLis(true)}>从现网 LIS 同步</Button>
                  </Space>

                  {labWarning && <Alert type="warning" showIcon message={labWarning} />}

                  {labReports.map((rep) => (
                    <Card
                      key={rep.id}
                      size="small"
                      title={`标本号 ${rep.lisBrxxId} · ${rep.specimenType || '检验'} · ${rep.deviceName || ''}`}
                      extra={
                        <Space>
                          <Tag color={rep.matchMode === 'EXACT_SQDH' ? 'green' : 'orange'}>{rep.matchMode}</Tag>
                          {rep.hasAbnormal && <Tag color="red">存在异常值</Tag>}
                        </Space>
                      }
                    >
                      {rep.matchHint && <Alert type="warning" showIcon message={rep.matchHint} style={{ marginBottom: 8 }} />}
                      <Table
                        size="small"
                        rowKey="itemCode"
                        pagination={false}
                        dataSource={rep.items}
                        columns={[
                          { title: '项目名称', dataIndex: 'name' },
                          { title: '简称', dataIndex: 'abbr', width: 80 },
                          {
                            title: '结果',
                            width: 110,
                            render: (_, r) => (
                              <Text strong type={r.flag ? 'danger' : undefined}>
                                {r.value} {r.flag}
                              </Text>
                            ),
                          },
                          { title: '单位', dataIndex: 'unit', width: 80 },
                          { title: '参考范围', dataIndex: 'refRange', width: 130 },
                        ]}
                      />
                    </Card>
                  ))}
                </Space>
              ),
            },
          ]}
        />
      </Card>
    </Space>
  );
}
