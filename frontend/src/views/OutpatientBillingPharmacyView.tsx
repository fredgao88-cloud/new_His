import { useEffect, useState } from 'react';
import {
  Button,
  Card,
  Col,
  Popconfirm,
  Row,
  Select,
  Space,
  Statistic,
  Table,
  Tabs,
  Tag,
  message,
} from 'antd';
import { ReloadOutlined } from '@ant-design/icons';
import { apiFetch } from '../api/client';
import PharmacyInventoryTab from './PharmacyInventoryTab';

interface PendingCharge {
  id: number;
  registrationId: number;
  regNo: string;
  patientName: string;
  mrn: string;
  itemCode: string;
  itemName: string;
  mrFeeCategory: string;
  quantity: number;
  unitPrice: number;
  amount: number;
}

interface SettlementRow {
  id: number;
  settleNo: string;
  settleType: string;
  patientName: string;
  mrn: string;
  feeType: string;
  totalAmount: number;
  selfPay: number;
  status: string;
  rowVersion: number;
}

interface DispenseRow {
  id: number;
  dispenseNo: string;
  patientName: string;
  mrn: string;
  pharmacyDeptName: string;
  status: string;
  rowVersion: number;
  items: Array<{
    id: number;
    batchNo: string;
    drugName: string;
    unit: string;
    quantity: number;
    returnedQty: number;
  }>;
}

interface DailySummaryResp {
  date: string;
  summary: {
    chargeCount: number;
    grossChargeAmount: number;
    refundCount: number;
    refundAmount: number;
    netAmount: number;
  };
}

export default function OutpatientBillingPharmacyView() {
  const [pending, setPending] = useState<PendingCharge[]>([]);
  const [payMethod, setPayMethod] = useState('CASH');
  const [settlements, setSettlements] = useState<SettlementRow[]>([]);
  const [daily, setDaily] = useState<DailySummaryResp | null>(null);
  const [dispPending, setDispPending] = useState<DispenseRow[]>([]);
  const [dispDone, setDispDone] = useState<DispenseRow[]>([]);

  const loadAll = async () => {
    const [p, s, d, dp, dd] = await Promise.all([
      apiFetch<PendingCharge[]>('/api/v1/billing/outpatient/pending'),
      apiFetch<SettlementRow[]>('/api/v1/billing/settlements'),
      apiFetch<DailySummaryResp>('/api/v1/billing/daily-summary'),
      apiFetch<DispenseRow[]>('/api/v1/pharmacy/dispense-queue?status=PENDING'),
      apiFetch<DispenseRow[]>('/api/v1/pharmacy/dispense-queue?status=COMPLETED'),
    ]);
    setPending(p);
    setSettlements(s);
    setDaily(d);
    setDispPending(dp);
    setDispDone(dd);
  };

  useEffect(() => {
    void loadAll();
  }, []);

  const handleSettleByReg = async (registrationId: number) => {
    try {
      const res = await apiFetch<{ settleNo: string; totalAmount: number }>('/api/v1/billing/outpatient/settle', {
        method: 'POST',
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: JSON.stringify({ registrationId, payMethod }),
      });
      message.success(`结算成功：${res.settleNo}（实收 ¥${Number(res.totalAmount).toFixed(2)}），药品已自动 FEFO 预占进入发药队列`);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '结算失败');
    }
  };

  const handleRefund = async (row: SettlementRow) => {
    try {
      const res = await apiFetch<{ refundSettleNo: string; refundAmount: number }>(
        `/api/v1/billing/settlements/${row.id}/refund`,
        {
          method: 'POST',
          body: JSON.stringify({ refundMode: 'FULL', reason: '门诊全退', rowVersion: row.rowVersion }),
        },
      );
      message.success(`退费成功：${res.refundSettleNo}（退还 ¥${Number(res.refundAmount).toFixed(2)}）`);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '退费失败');
    }
  };

  const handleConfirmDispense = async (row: DispenseRow) => {
    try {
      await apiFetch(`/api/v1/pharmacy/dispenses/${row.id}/confirm`, {
        method: 'POST',
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: JSON.stringify({ rowVersion: row.rowVersion }),
      });
      message.success(`发药确认成功：${row.dispenseNo}（库存已实扣并写入 DISPENSE_OUT 流水）`);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '发药确认失败');
    }
  };

  const handleReturnAll = async (row: DispenseRow) => {
    const items = row.items
      .filter((i) => i.quantity - i.returnedQty > 0)
      .map((i) => ({ dispenseItemId: i.id, returnQty: i.quantity - i.returnedQty }));
    if (items.length === 0) return;
    try {
      const res = await apiFetch<{ returnDispenseNo: string }>(`/api/v1/pharmacy/dispenses/${row.id}/return`, {
        method: 'POST',
        body: JSON.stringify({ items, reason: '患者退药' }),
      });
      message.success(`退药入库成功：${res.returnDispenseNo}，已写 RETURN_IN 流水与负费用行`);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '退药失败');
    }
  };

  return (
    <Space direction="vertical" size={12} style={{ width: '100%' }}>
      {daily && (
        <Row gutter={8}>
          <Col span={6}><Card size="small"><Statistic title="今日收费笔数" value={daily.summary.chargeCount} /></Card></Col>
          <Col span={6}><Card size="small"><Statistic title="今日实收总额" prefix="¥" precision={2} value={daily.summary.grossChargeAmount} /></Card></Col>
          <Col span={6}><Card size="small"><Statistic title="今日退费总额" prefix="¥" precision={2} value={daily.summary.refundAmount} /></Card></Col>
          <Col span={6}><Card size="small"><Statistic title="今日日结净额" prefix="¥" precision={2} value={daily.summary.netAmount} /></Card></Col>
        </Row>
      )}

      <Card
        size="small"
        extra={
          <Space>
            <Select
              size="small"
              value={payMethod}
              onChange={setPayMethod}
              style={{ width: 110 }}
              options={[
                { value: 'CASH', label: '现金' },
                { value: 'WECHAT', label: '微信' },
                { value: 'ALIPAY', label: '支付宝' },
                { value: 'POS', label: '银行卡' },
              ]}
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
              key: 'pending',
              label: `待收费明细 (${pending.length})`,
              children: (
                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={pending}
                  columns={[
                    { title: '门诊号', dataIndex: 'regNo', width: 160 },
                    { title: '患者', render: (_, r) => `${r.patientName} (${r.mrn})`, width: 160 },
                    { title: '项目名称', dataIndex: 'itemName' },
                    { title: '病案分类', dataIndex: 'mrFeeCategory', width: 120, render: (v: string) => <Tag>{v}</Tag> },
                    { title: '数量', dataIndex: 'quantity', width: 70 },
                    { title: '金额', dataIndex: 'amount', width: 90, render: (v: number) => `¥${Number(v).toFixed(2)}` },
                    {
                      title: '操作',
                      width: 110,
                      render: (_, r) => (
                        <Button size="small" type="primary" onClick={() => void handleSettleByReg(r.registrationId)}>
                          整单结算
                        </Button>
                      ),
                    },
                  ]}
                />
              ),
            },
            {
              key: 'settlements',
              label: `已结算与退费 (${settlements.length})`,
              children: (
                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={settlements}
                  columns={[
                    { title: '结算单号', dataIndex: 'settleNo', width: 165 },
                    { title: '类型', dataIndex: 'settleType', width: 110, render: (v: string) => <Tag color={v === 'CHARGE' ? 'blue' : 'red'}>{v}</Tag> },
                    { title: '患者', render: (_, r) => `${r.patientName} (${r.mrn})`, width: 160 },
                    { title: '费别', dataIndex: 'feeType', width: 90 },
                    { title: '总金额', dataIndex: 'totalAmount', width: 95, render: (v: number) => `¥${Number(v).toFixed(2)}` },
                    { title: '状态', dataIndex: 'status', width: 100, render: (v: string) => <Tag color={v === 'SETTLED' ? 'green' : 'default'}>{v}</Tag> },
                    {
                      title: '操作',
                      width: 100,
                      render: (_, r) =>
                        r.settleType === 'CHARGE' && r.status === 'SETTLED' ? (
                          <Popconfirm title="确认整单退费红冲？" onConfirm={() => void handleRefund(r)}>
                            <Button size="small" danger>
                              整单退费
                            </Button>
                          </Popconfirm>
                        ) : (
                          '-'
                        ),
                    },
                  ]}
                />
              ),
            },
            {
              key: 'dispense-pending',
              label: `药房待发药队列 (${dispPending.length})`,
              children: (
                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={dispPending}
                  columns={[
                    { title: '发药单号', dataIndex: 'dispenseNo', width: 165 },
                    { title: '患者', render: (_, r) => `${r.patientName} (${r.mrn})`, width: 160 },
                    { title: '发药药房', dataIndex: 'pharmacyDeptName', width: 100 },
                    {
                      title: '预占批次与药品明细',
                      render: (_, r) => (
                        <Space wrap size={4}>
                          {r.items.map((it) => (
                            <Tag key={it.id} color="cyan">{`${it.drugName} ×${it.quantity}${it.unit} [批号:${it.batchNo}]`}</Tag>
                          ))}
                        </Space>
                      ),
                    },
                    {
                      title: '操作',
                      width: 110,
                      render: (_, r) => (
                        <Button size="small" type="primary" onClick={() => void handleConfirmDispense(r)}>
                          确认发药
                        </Button>
                      ),
                    },
                  ]}
                />
              ),
            },
            {
              key: 'dispense-done',
              label: `已发药与退药 (${dispDone.length})`,
              children: (
                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={dispDone}
                  columns={[
                    { title: '发药单号', dataIndex: 'dispenseNo', width: 165 },
                    { title: '患者', render: (_, r) => `${r.patientName} (${r.mrn})`, width: 160 },
                    {
                      title: '发药/已退明细',
                      render: (_, r) => (
                        <Space wrap size={4}>
                          {r.items.map((it) => (
                            <Tag key={it.id}>{`${it.drugName} 发:${it.quantity} 退:${it.returnedQty}`}</Tag>
                          ))}
                        </Space>
                      ),
                    },
                    {
                      title: '操作',
                      width: 100,
                      render: (_, r) => (
                        <Popconfirm title="确认办理退药入库？" onConfirm={() => void handleReturnAll(r)}>
                          <Button size="small" danger>
                            退药入库
                          </Button>
                        </Popconfirm>
                      ),
                    },
                  ]}
                />
              ),
            },
            {
              key: 'inventory',
              label: '库存、采购入库与效期预警',
              children: <PharmacyInventoryTab />,
            },
          ]}
        />
      </Card>
    </Space>
  );
}
