import { useEffect, useState } from 'react';
import {
  Button,
  Card,
  Col,
  InputNumber,
  Modal,
  Popconfirm,
  Row,
  Select,
  Space,
  Statistic,
  Table,
  Tabs,
  Tag,
  Tooltip,
  Typography,
  message,
} from 'antd';
import { CheckCircleOutlined, PlayCircleOutlined, PrinterOutlined, ReloadOutlined } from '@ant-design/icons';
import { apiFetch, WardItem } from '../api/client';
import { printInpatientDailyFee } from '../utils/clinicalPrint';

const { Text } = Typography;

interface NoticeRow {
  id: number;
  noticeNo: string;
  patientId: number;
  patientName: string;
  mrn: string;
  targetDeptId: number;
  targetDeptName: string;
  targetWardId: number;
  targetWardName: string;
  feeType: string;
  admitDiagName: string;
  prepaySuggest: number;
}

interface AdmissionRow {
  id: number;
  admNo: string;
  patientId: number;
  patientName: string;
  mrn: string;
  deptName: string;
  wardId: number;
  wardName: string;
  bedNo: string | null;
  feeType: string;
  admitDiagName: string;
  status: string;
  rowVersion: number;
  depositBalance: number;
  totalFee: number;
  allowedActions: string[];
  disabledReasons: Record<string, string>;
}

interface BedRow {
  id: number;
  bedNo: string;
  bedStatus: string;
  admNo: string | null;
  patientName: string | null;
}

interface OrderRow {
  id: number;
  orderNo: string;
  groupNo: number | null;
  orderType: string;
  itemType: string;
  itemName: string;
  frequency: string | null;
  quantity: number;
  unit: string | null;
  unitPrice: number;
  status: string;
  orderedByName: string | null;
  verifiedByName: string | null;
  rowVersion: number;
  allowedActions: string[];
  disabledReasons: Record<string, string>;
}

export default function InpatientNurseView({ wards }: { wards: WardItem[] }) {
  const [notices, setNotices] = useState<NoticeRow[]>([]);
  const [admissions, setAdmissions] = useState<AdmissionRow[]>([]);
  const [selectedWardId, setSelectedWardId] = useState<number>(wards[0]?.id ?? 1);
  const [beds, setBeds] = useState<BedRow[]>([]);
  const [selectedAdm, setSelectedAdm] = useState<AdmissionRow | null>(null);
  const [orders, setOrders] = useState<OrderRow[]>([]);
  const [selectedOrderIds, setSelectedOrderIds] = useState<number[]>([]);
  const [enterModalAdm, setEnterModalAdm] = useState<AdmissionRow | null>(null);
  const [targetBedId, setTargetBedId] = useState<number | undefined>();
  const [depositAmt, setDepositAmt] = useState<number>(2000);

  const loadAll = async () => {
    const [n, a, b] = await Promise.all([
      apiFetch<NoticeRow[]>('/api/v1/inpatient/admission-notices'),
      apiFetch<AdmissionRow[]>('/api/v1/inpatient/admissions'),
      apiFetch<BedRow[]>(`/api/v1/inpatient/wards/${selectedWardId}/beds`),
    ]);
    setNotices(n);
    setAdmissions(a);
    setBeds(b);
    if (selectedAdm) {
      const updated = a.find((x) => x.id === selectedAdm.id) ?? null;
      setSelectedAdm(updated);
      if (updated) {
        setOrders(await apiFetch<OrderRow[]>(`/api/v1/inpatient/admissions/${updated.id}/orders`));
      }
    }
  };

  useEffect(() => {
    void loadAll();
  }, [selectedWardId]);

  const handleAdmitFromNotice = async (n: NoticeRow) => {
    try {
      const res = await apiFetch<{ admNo: string }>('/api/v1/inpatient/admissions', {
        method: 'POST',
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: JSON.stringify({
          patientId: n.patientId,
          noticeId: n.id,
          deptId: n.targetDeptId,
          wardId: n.targetWardId,
          feeType: n.feeType,
          admitDiagName: n.admitDiagName,
          initialDeposit: n.prepaySuggest || depositAmt,
          depositPayMethod: 'CASH',
        }),
      });
      message.success(`入院登记成功：住院号 ${res.admNo}（已收预交金，待护士站入区分床）`);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '办理入院失败');
    }
  };

  const handleEnterWard = async () => {
    if (!enterModalAdm || !targetBedId) return;
    try {
      const res = await apiFetch<{ bedNo: string }>(`/api/v1/inpatient/admissions/${enterModalAdm.id}/enter-ward`, {
        method: 'POST',
        body: JSON.stringify({
          wardId: selectedWardId,
          bedId: targetBedId,
          rowVersion: enterModalAdm.rowVersion,
        }),
      });
      message.success(`入区分床成功：已分配 ${res.bedNo}`);
      setEnterModalAdm(null);
      setTargetBedId(undefined);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '入区分床失败');
    }
  };

  const handleSelectAdmForOrders = async (adm: AdmissionRow) => {
    setSelectedAdm(adm);
    setSelectedOrderIds([]);
    setOrders(await apiFetch<OrderRow[]>(`/api/v1/inpatient/admissions/${adm.id}/orders`));
  };

  const handleBatchVerify = async () => {
    if (!selectedAdm || selectedOrderIds.length === 0) return;
    const items = orders
      .filter((o) => selectedOrderIds.includes(o.id))
      .map((o) => ({ orderId: o.id, rowVersion: o.rowVersion }));
    try {
      const res = await apiFetch<{ verifiedCount: number; verifiedBy: string }>('/api/v1/inpatient/orders/verify-batch', {
        method: 'POST',
        body: JSON.stringify({ admissionId: selectedAdm.id, items }),
      });
      message.success(`批量审核成功：${res.verifiedCount} 条（审核护士：${res.verifiedBy}）`);
      setSelectedOrderIds([]);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '批量审核失败');
    }
  };

  const handleBatchExecute = async () => {
    if (!selectedAdm || selectedOrderIds.length === 0) return;
    const items = orders
      .filter((o) => selectedOrderIds.includes(o.id))
      .map((o) => ({ orderId: o.id, rowVersion: o.rowVersion, execSeq: 1 }));
    try {
      const res = await apiFetch<{ executedCount: number; totalBilledAmount: number; executedBy: string }>(
        '/api/v1/inpatient/orders/execute-batch',
        {
          method: 'POST',
          body: JSON.stringify({ admissionId: selectedAdm.id, items }),
        },
      );
      message.success(`执行计费一步完成：${res.executedCount} 条，入账 ¥${Number(res.totalBilledAmount).toFixed(2)}（执行护士：${res.executedBy}）`);
      setSelectedOrderIds([]);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '批量执行失败');
    }
  };

  const handleBatchConfirmStop = async () => {
    if (!selectedAdm || selectedOrderIds.length === 0) return;
    const items = orders
      .filter((o) => selectedOrderIds.includes(o.id))
      .map((o) => ({ orderId: o.id, rowVersion: o.rowVersion }));
    try {
      await apiFetch('/api/v1/inpatient/orders/confirm-stop-batch', {
        method: 'POST',
        body: JSON.stringify({ admissionId: selectedAdm.id, items }),
      });
      message.success('停嘱确认完成');
      setSelectedOrderIds([]);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '停嘱确认失败');
    }
  };

  const handlePrintDailyFee = async (adm: AdmissionRow) => {
    try {
      const fee = await apiFetch<{
        depositBalance: number;
        totalFee: number;
        items: Array<{ chargeDate: string; itemName: string; mrFeeCategory: string; quantity: number; unitPrice: number; amount: number }>;
      }>(`/api/v1/billing/inpatient/admissions/${adm.id}/fee-summary`);
      printInpatientDailyFee({
        admNo: adm.admNo,
        patientName: adm.patientName,
        mrn: adm.mrn,
        wardName: adm.wardName,
        bedNo: adm.bedNo,
        depositBalance: fee.depositBalance,
        totalFee: fee.totalFee,
        items: fee.items,
      });
    } catch (e) {
      message.error(e instanceof Error ? e.message : '拉取一日清单失败');
    }
  };

  const handleDischargeSettle = async (adm: AdmissionRow) => {
    try {
      const res = await apiFetch<{ settleNo: string; totalAmount: number; depositRefunded: number; extraPaid: number; bedAutoDaysAdded: number }>(
        `/api/v1/billing/inpatient/admissions/${adm.id}/discharge-settle`,
        {
          method: 'POST',
          body: JSON.stringify({ payMethod: 'CASH', dailyBedFee: 40, rowVersion: adm.rowVersion }),
        },
      );
      message.success(
        `出院结算成功：${res.settleNo}（补算床位 ${res.bedAutoDaysAdded} 天，总费 ¥${Number(res.totalAmount).toFixed(2)}，退预交金 ¥${Number(res.depositRefunded).toFixed(2)}，补交 ¥${Number(res.extraPaid).toFixed(2)}，床位已释放）`,
      );
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '出院结算失败');
    }
  };

  return (
    <Card
      size="small"
      title="住院登记、护士站分床、医嘱审核执行与出院结算"
      extra={
        <Space>
          <Select
            size="small"
            style={{ width: 150 }}
            value={selectedWardId}
            onChange={setSelectedWardId}
            options={wards.map((w) => ({ value: w.id, label: w.name }))}
          />
          <Button size="small" icon={<ReloadOutlined />} onClick={() => void loadAll()}>
            刷新
          </Button>
        </Space>
      }
    >
      <Tabs
        items={[
          {
            key: 'admit',
            label: `1. 待办入院住院证 (${notices.length})`,
            children: (
              <Space direction="vertical" style={{ width: '100%' }}>
                <Space>
                  <Text>默认首交预交金：</Text>
                  <InputNumber min={0} step={500} value={depositAmt} onChange={(v) => setDepositAmt(v ?? 2000)} />
                </Space>
                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={notices}
                  columns={[
                    { title: '住院证号', dataIndex: 'noticeNo', width: 170 },
                    { title: '患者', render: (_, r) => `${r.patientName} (${r.mrn})`, width: 170 },
                    { title: '拟入科室/病区', render: (_, r) => `${r.targetDeptName} / ${r.targetWardName}`, width: 200 },
                    { title: '入院诊断', dataIndex: 'admitDiagName' },
                    { title: '建议预交金', dataIndex: 'prepaySuggest', width: 100, render: (v: number) => `¥${Number(v).toFixed(2)}` },
                    {
                      title: '操作',
                      width: 130,
                      render: (_, r) => (
                        <Button size="small" type="primary" onClick={() => void handleAdmitFromNotice(r)}>
                          办理入院登记
                        </Button>
                      ),
                    },
                  ]}
                />
              </Space>
            ),
          },
          {
            key: 'beds',
            label: `2. 病区床位图与入区分床 (${admissions.filter((a) => a.status === 'REGISTERED').length} 待入区)`,
            children: (
              <Space direction="vertical" size={12} style={{ width: '100%' }}>
                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={admissions}
                  columns={[
                    { title: '住院号', dataIndex: 'admNo', width: 165 },
                    { title: '患者', render: (_, r) => `${r.patientName} (${r.mrn})`, width: 160 },
                    { title: '病区/床号', render: (_, r) => `${r.wardName} / ${r.bedNo || '未分床'}`, width: 150 },
                    { title: '预交金余额', dataIndex: 'depositBalance', width: 100, render: (v: number) => `¥${Number(v).toFixed(2)}` },
                    { title: '累计费用', dataIndex: 'totalFee', width: 95, render: (v: number) => `¥${Number(v).toFixed(2)}` },
                    { title: '状态', dataIndex: 'status', width: 135, render: (v: string) => <Tag color={v === 'IN_WARD' ? 'green' : v === 'DISCHARGE_ORDERED' ? 'orange' : 'blue'}>{v}</Tag> },
                    {
                      title: '操作',
                      width: 320,
                      render: (_, r) => (
                        <Space wrap>
                          {r.allowedActions.includes('ENTER_WARD') && (
                            <Button size="small" type="primary" onClick={() => setEnterModalAdm(r)}>
                              入区分床
                            </Button>
                          )}
                          <Button size="small" onClick={() => void handleSelectAdmForOrders(r)}>
                            处理医嘱
                          </Button>
                          <Button size="small" icon={<PrinterOutlined />} onClick={() => void handlePrintDailyFee(r)}>
                            一日清单
                          </Button>
                          {r.allowedActions.includes('DISCHARGE_SETTLE') ? (
                            <Popconfirm title="确认办理出院结算并释放病床？" onConfirm={() => void handleDischargeSettle(r)}>
                              <Button size="small" danger>
                                出院结算
                              </Button>
                            </Popconfirm>
                          ) : (
                            <Tooltip title={r.disabledReasons.DISCHARGE_SETTLE || '需先开出院通知'}>
                              <Button size="small" disabled>
                                出院结算
                              </Button>
                            </Tooltip>
                          )}
                        </Space>
                      ),
                    },
                  ]}
                />

                <Row gutter={[8, 8]}>
                  {beds.map((b) => (
                    <Col span={4} key={b.id}>
                      <Card
                        size="small"
                        style={{
                          background: b.bedStatus === 'VACANT' ? '#f6ffed' : '#e6f4ff',
                          borderColor: b.bedStatus === 'VACANT' ? '#b7eb8f' : '#91caff',
                        }}
                      >
                        <Statistic
                          title={b.bedNo}
                          value={b.patientName || '空床'}
                          valueStyle={{ fontSize: 14, color: b.bedStatus === 'VACANT' ? '#389e0d' : '#0958d9' }}
                        />
                      </Card>
                    </Col>
                  ))}
                </Row>
              </Space>
            ),
          },
          {
            key: 'orders',
            label: `3. 护士站医嘱审核与执行计费`,
            children: (
              <Space direction="vertical" size={10} style={{ width: '100%' }}>
                <Space wrap>
                  <Select
                    style={{ width: 280 }}
                    placeholder="选择在院患者"
                    value={selectedAdm?.id}
                    onChange={(id) => {
                      const found = admissions.find((a) => a.id === id);
                      if (found) void handleSelectAdmForOrders(found);
                    }}
                    options={admissions.map((a) => ({
                      value: a.id,
                      label: `${a.bedNo || '未分床'} · ${a.patientName} (${a.admNo}) [${a.status}]`,
                    }))}
                  />
                  <Button type="primary" icon={<CheckCircleOutlined />} disabled={selectedOrderIds.length === 0} onClick={() => void handleBatchVerify()}>
                    批量医嘱审核
                  </Button>
                  <Button type="primary" style={{ background: '#389e0d' }} icon={<PlayCircleOutlined />} disabled={selectedOrderIds.length === 0} onClick={() => void handleBatchExecute()}>
                    批量执行并计费
                  </Button>
                  <Button danger disabled={selectedOrderIds.length === 0} onClick={() => void handleBatchConfirmStop()}>
                    批量确认停嘱
                  </Button>
                </Space>

                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  rowSelection={{
                    selectedRowKeys: selectedOrderIds,
                    onChange: (keys) => setSelectedOrderIds(keys.map(Number)),
                  }}
                  dataSource={orders}
                  columns={[
                    { title: '组号', dataIndex: 'groupNo', width: 75, render: (v: number | null) => (v ? <Tag color="purple">组{v}</Tag> : '-') },
                    { title: '长/临', dataIndex: 'orderType', width: 95 },
                    { title: '医嘱内容', dataIndex: 'itemName' },
                    { title: '频次', dataIndex: 'frequency', width: 75 },
                    { title: '数量', render: (_, r) => `${r.quantity}${r.unit || ''}`, width: 80 },
                    { title: '单价', dataIndex: 'unitPrice', width: 85, render: (v: number) => `¥${Number(v).toFixed(2)}` },
                    { title: '开立医生', dataIndex: 'orderedByName', width: 85 },
                    { title: '审核护士', dataIndex: 'verifiedByName', width: 85, render: (v: string | null) => v || '-' },
                    {
                      title: '状态与原因',
                      width: 190,
                      render: (_, r) => (
                        <Space>
                          <Tag color={r.status === 'VERIFIED' ? 'cyan' : r.status === 'EXECUTED' || r.status === 'EXECUTING' ? 'green' : r.status === 'STOP_REQUESTED' ? 'orange' : 'blue'}>
                            {r.status}
                          </Tag>
                          {r.disabledReasons.EXECUTE && (
                            <Tooltip title={r.disabledReasons.EXECUTE}>
                              <Tag color="default">不可执行原因</Tag>
                            </Tooltip>
                          )}
                        </Space>
                      ),
                    },
                  ]}
                />
              </Space>
            ),
          },
        ]}
      />

      <Modal
        open={Boolean(enterModalAdm)}
        title={`护士站入区分床：${enterModalAdm?.patientName ?? ''} (${enterModalAdm?.admNo ?? ''})`}
        onCancel={() => setEnterModalAdm(null)}
        onOk={handleEnterWard}
      >
        <Select
          style={{ width: '100%' }}
          placeholder="请选择空闲病床"
          value={targetBedId}
          onChange={setTargetBedId}
          options={beds.filter((b) => b.bedStatus === 'VACANT').map((b) => ({ value: b.id, label: b.bedNo }))}
        />
      </Modal>
    </Card>
  );
}
