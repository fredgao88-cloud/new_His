import { useEffect, useState } from 'react';
import {
  Button,
  Card,
  Col,
  Form,
  Input,
  InputNumber,
  Modal,
  Row,
  Segmented,
  Select,
  Space,
  Statistic,
  Table,
  Tag,
  Typography,
  message,
} from 'antd';
import { EditOutlined, HistoryOutlined, PlusOutlined, ReloadOutlined, SearchOutlined } from '@ant-design/icons';
import { apiFetch } from '../api/client';

const { Text } = Typography;

interface InvSummary {
  totalBatches: number;
  totalQty: number;
  totalCostValue: number;
  lowStockCount: number;
  nearExpiryCount: number;
  expiredCount: number;
}

interface BatchRow {
  id: number;
  warehouseDeptName: string;
  drugCode: string | null;
  drugName: string | null;
  spec: string | null;
  unit: string | null;
  batchNo: string;
  expiryDate: string;
  daysToExpiry: number;
  costPrice: number;
  qtyAvailable: number;
  qtyReserved: number;
  freeQty: number;
  rowVersion: number;
}

interface LedgerRow {
  id: number;
  batchNo: string;
  drugName: string | null;
  unit: string | null;
  warehouseDeptName: string;
  changeType: string;
  qtyDelta: number;
  qtyAfter: number;
  operatedByName: string | null;
  operatedAt: string;
}

export default function PharmacyInventoryTab() {
  const [summary, setSummary] = useState<InvSummary | null>(null);
  const [filter, setFilter] = useState<string>('ALL');
  const [q, setQ] = useState('');
  const [page, setPage] = useState(1);
  const [total, setTotal] = useState(0);
  const [batches, setBatches] = useState<BatchRow[]>([]);
  const [loading, setLoading] = useState(false);

  // 采购入库弹窗
  const [purchaseOpen, setPurchaseOpen] = useState(false);
  const [drugOpts, setDrugOpts] = useState<Array<{ value: number; label: string }>>([]);
  const [purchaseForm] = Form.useForm();

  // 盘点调整弹窗
  const [adjustBatch, setAdjustBatch] = useState<BatchRow | null>(null);
  const [actualQty, setActualQty] = useState<number>(0);

  // 流水弹窗
  const [ledgerOpen, setLedgerOpen] = useState(false);
  const [ledgerType, setLedgerType] = useState<string | undefined>();
  const [ledgers, setLedgers] = useState<LedgerRow[]>([]);

  const loadData = async (f = filter, kw = q, p = page) => {
    setLoading(true);
    try {
      const params = new URLSearchParams({ filter: f, page: String(p), pageSize: '15' });
      if (kw) params.set('q', kw);
      const [s, b] = await Promise.all([
        apiFetch<InvSummary>('/api/v1/pharmacy/inventory/summary'),
        apiFetch<{ total: number; items: BatchRow[] }>(`/api/v1/pharmacy/inventory/batches?${params}`),
      ]);
      setSummary(s);
      setTotal(b.total);
      setBatches(b.items);
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void loadData('ALL', '', 1);
  }, []);

  const searchDrugs = async (kw: string) => {
    if (!kw.trim()) return;
    const res = await apiFetch<{ items: Array<{ id: number; drugCode: string; name: string; spec: string | null; baseUnit: string }> }>(
      `/api/v1/dict/drugs?q=${encodeURIComponent(kw)}&pageSize=15`,
    );
    setDrugOpts(res.items.map((d) => ({ value: d.id, label: `${d.name} ${d.spec || ''} [${d.drugCode}/${d.baseUnit}]` })));
  };

  const handlePurchaseIn = async (values: Record<string, unknown>) => {
    try {
      const res = await apiFetch<{ batchNo: string; qtyAfter: number }>('/api/v1/pharmacy/inventory/purchase-in', {
        method: 'POST',
        body: JSON.stringify(values),
      });
      message.success(`采购入库成功：批号 ${res.batchNo}，当前结存 ${res.qtyAfter}`);
      setPurchaseOpen(false);
      purchaseForm.resetFields();
      await loadData();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '入库失败');
    }
  };

  const handleAdjust = async () => {
    if (!adjustBatch) return;
    try {
      const res = await apiFetch<{ delta: number; qtyAfter: number }>('/api/v1/pharmacy/inventory/adjust', {
        method: 'POST',
        body: JSON.stringify({
          batchId: adjustBatch.id,
          actualQtyAvailable: actualQty,
          reason: '药房盘点调整',
          rowVersion: adjustBatch.rowVersion,
        }),
      });
      message.success(`盘点调整完成：盈亏 ${res.delta >= 0 ? '+' : ''}${res.delta}，最新可用库存 ${res.qtyAfter}`);
      setAdjustBatch(null);
      await loadData();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '盘点调整失败');
    }
  };

  const openLedger = async (batchId?: number, cType = ledgerType) => {
    setLedgerOpen(true);
    const params = new URLSearchParams({ pageSize: '80' });
    if (batchId) params.set('batchId', String(batchId));
    if (cType) params.set('changeType', cType);
    setLedgers(await apiFetch<LedgerRow[]>(`/api/v1/pharmacy/inventory/ledger?${params}`));
  };

  return (
    <Space direction="vertical" size={12} style={{ width: '100%' }}>
      {summary && (
        <Row gutter={8}>
          <Col span={5}>
            <Card size="small" hoverable onClick={() => { setFilter('ALL'); setPage(1); void loadData('ALL', q, 1); }}>
              <Statistic title="在库批次总数" value={summary.totalBatches} />
            </Card>
          </Col>
          <Col span={5}>
            <Card size="small">
              <Statistic title="库存总成本" prefix="¥" precision={2} value={summary.totalCostValue} />
            </Card>
          </Col>
          <Col span={5}>
            <Card size="small" hoverable onClick={() => { setFilter('LOW_STOCK'); setPage(1); void loadData('LOW_STOCK', q, 1); }}>
              <Statistic title="低库存预警 (≤10)" value={summary.lowStockCount} valueStyle={{ color: '#d97706' }} />
            </Card>
          </Col>
          <Col span={5}>
            <Card size="small" hoverable onClick={() => { setFilter('NEAR_EXPIRY'); setPage(1); void loadData('NEAR_EXPIRY', q, 1); }}>
              <Statistic title="30天近效期" value={summary.nearExpiryCount} valueStyle={{ color: '#ea580c' }} />
            </Card>
          </Col>
          <Col span={4}>
            <Card size="small" hoverable onClick={() => { setFilter('EXPIRED'); setPage(1); void loadData('EXPIRED', q, 1); }}>
              <Statistic title="已过期批次" value={summary.expiredCount} valueStyle={{ color: '#dc2626' }} />
            </Card>
          </Col>
        </Row>
      )}

      <Space wrap style={{ width: '100%', justifyContent: 'space-between' }}>
        <Space wrap>
          <Segmented
            value={filter}
            onChange={(v) => {
              const f = String(v);
              setFilter(f);
              setPage(1);
              void loadData(f, q, 1);
            }}
            options={[
              { value: 'ALL', label: '全部批次' },
              { value: 'LOW_STOCK', label: '低库存' },
              { value: 'NEAR_EXPIRY', label: '30天近效期' },
              { value: 'EXPIRED', label: '已过期' },
            ]}
          />
          <Input
            allowClear
            style={{ width: 240 }}
            prefix={<SearchOutlined />}
            placeholder="药品名 / 拼音码 / 批号"
            value={q}
            onChange={(e) => setQ(e.target.value)}
            onPressEnter={() => { setPage(1); void loadData(filter, q, 1); }}
          />
          <Button onClick={() => { setPage(1); void loadData(filter, q, 1); }}>查询</Button>
        </Space>

        <Space>
          <Button type="primary" icon={<PlusOutlined />} onClick={() => setPurchaseOpen(true)}>
            采购入库
          </Button>
          <Button icon={<HistoryOutlined />} onClick={() => void openLedger()}>
            进销存流水
          </Button>
          <Button icon={<ReloadOutlined />} onClick={() => void loadData()} />
        </Space>
      </Space>

      <Table
        size="small"
        rowKey="id"
        loading={loading}
        dataSource={batches}
        pagination={{
          current: page,
          pageSize: 15,
          total,
          showSizeChanger: false,
          onChange: (p) => { setPage(p); void loadData(filter, q, p); },
        }}
        columns={[
          { title: '库房', dataIndex: 'warehouseDeptName', width: 90 },
          { title: '药品名称', render: (_, r) => `${r.drugName || '-'} ${r.spec || ''}` },
          { title: '批号', dataIndex: 'batchNo', width: 135 },
          {
            title: '有效期至',
            width: 145,
            render: (_, r) => {
              const d = r.expiryDate?.slice(0, 10);
              if (r.daysToExpiry < 0) return <Tag color="red">{`${d} (已过期)`}</Tag>;
              if (r.daysToExpiry <= 30) return <Tag color="orange">{`${d} (${r.daysToExpiry}天)`}</Tag>;
              return d;
            },
          },
          { title: '进价', dataIndex: 'costPrice', width: 85, render: (v: number) => `¥${Number(v).toFixed(2)}` },
          { title: '可用库存', width: 90, render: (_, r) => `${Number(r.qtyAvailable).toFixed(2)}${r.unit || ''}` },
          { title: '已预占', dataIndex: 'qtyReserved', width: 80, render: (v: number) => (Number(v) > 0 ? <Tag color="blue">{Number(v).toFixed(2)}</Tag> : '0') },
          {
            title: '可售余量',
            dataIndex: 'freeQty',
            width: 90,
            render: (v: number) => (Number(v) <= 10 ? <Text type="danger" strong>{Number(v).toFixed(2)}</Text> : Number(v).toFixed(2)),
          },
          {
            title: '操作',
            width: 135,
            render: (_, r) => (
              <Space>
                <Button
                  size="small"
                  icon={<EditOutlined />}
                  onClick={() => { setAdjustBatch(r); setActualQty(Number(r.qtyAvailable)); }}
                >
                  盘点
                </Button>
                <Button size="small" type="link" onClick={() => void openLedger(r.id)}>
                  流水
                </Button>
              </Space>
            ),
          },
        ]}
      />

      {/* 采购入库弹窗 */}
      <Modal
        open={purchaseOpen}
        title="药品采购入库（自动生成 PURCHASE_IN 不可变流水）"
        onCancel={() => setPurchaseOpen(false)}
        onOk={() => purchaseForm.submit()}
      >
        <Form
          form={purchaseForm}
          layout="vertical"
          initialValues={{ expiryDate: '2028-12-31', costPrice: 12.5, quantity: 50 }}
          onFinish={handlePurchaseIn}
        >
          <Form.Item label="选择药品" name="drugId" rules={[{ required: true, message: '请检索并选择药品' }]}>
            <Select
              showSearch
              filterOption={false}
              placeholder="输入拼音码/名称检索药品"
              onSearch={(v) => void searchDrugs(v)}
              options={drugOpts}
            />
          </Form.Item>
          <Row gutter={8}>
            <Col span={12}>
              <Form.Item label="药品批号" name="batchNo" rules={[{ required: true }]}>
                <Input placeholder="如 B2026120801" />
              </Form.Item>
            </Col>
            <Col span={12}>
              <Form.Item label="有效期至 (YYYY-MM-DD)" name="expiryDate" rules={[{ required: true }]}>
                <Input placeholder="2028-12-31" />
              </Form.Item>
            </Col>
          </Row>
          <Row gutter={8}>
            <Col span={12}>
              <Form.Item label="进价（元）" name="costPrice" rules={[{ required: true }]}>
                <InputNumber min={0} step={0.5} precision={4} style={{ width: '100%' }} />
              </Form.Item>
            </Col>
            <Col span={12}>
              <Form.Item label="入库数量" name="quantity" rules={[{ required: true }]}>
                <InputNumber min={0.01} step={10} style={{ width: '100%' }} />
              </Form.Item>
            </Col>
          </Row>
        </Form>
      </Modal>

      {/* 盘点调整弹窗 */}
      <Modal
        open={Boolean(adjustBatch)}
        title={`库存盘点调整：${adjustBatch?.drugName ?? ''} [批号:${adjustBatch?.batchNo ?? ''}]`}
        onCancel={() => setAdjustBatch(null)}
        onOk={handleAdjust}
      >
        <Space direction="vertical" style={{ width: '100%' }}>
          <Text>
            账面可用：<strong>{adjustBatch?.qtyAvailable}</strong> · 当前已预占（不可低于此值）：
            <Tag color="blue">{adjustBatch?.qtyReserved}</Tag>
          </Text>
          <InputNumber
            style={{ width: '100%' }}
            min={Number(adjustBatch?.qtyReserved ?? 0)}
            value={actualQty}
            onChange={(v) => setActualQty(v ?? 0)}
            addonBefore="实盘数量"
          />
        </Space>
      </Modal>

      {/* 不可变进销存流水弹窗 */}
      <Modal
        open={ledgerOpen}
        width={920}
        title="药房不可变进销存流水（inv_stock_ledger）"
        footer={null}
        onCancel={() => setLedgerOpen(false)}
      >
        <Space style={{ marginBottom: 10 }}>
          <Select
            allowClear
            style={{ width: 160 }}
            placeholder="按变更类型筛选"
            value={ledgerType}
            onChange={(v) => { setLedgerType(v); void openLedger(undefined, v); }}
            options={[
              { value: 'PURCHASE_IN', label: '采购入库' },
              { value: 'DISPENSE_OUT', label: '发药出库' },
              { value: 'RETURN_IN', label: '退药入库' },
              { value: 'ADJUST', label: '盘点调整' },
              { value: 'INIT_STOCK', label: '期初导入' },
            ]}
          />
        </Space>
        <Table
          size="small"
          rowKey="id"
          pagination={{ pageSize: 12 }}
          dataSource={ledgers}
          columns={[
            { title: '时间', dataIndex: 'operatedAt', width: 165, render: (v: string) => v?.replace('T', ' ').slice(0, 19) },
            { title: '类型', dataIndex: 'changeType', width: 115, render: (v: string) => <Tag color={v.endsWith('_IN') ? 'green' : v === 'DISPENSE_OUT' ? 'blue' : 'orange'}>{v}</Tag> },
            { title: '药品', dataIndex: 'drugName' },
            { title: '批号', dataIndex: 'batchNo', width: 125 },
            {
              title: '变动量',
              dataIndex: 'qtyDelta',
              width: 90,
              render: (v: number) => (
                <Text strong type={Number(v) >= 0 ? 'success' : 'danger'}>
                  {Number(v) >= 0 ? `+${Number(v).toFixed(2)}` : Number(v).toFixed(2)}
                </Text>
              ),
            },
            { title: '结存', dataIndex: 'qtyAfter', width: 85, render: (v: number) => Number(v).toFixed(2) },
            { title: '操作人', dataIndex: 'operatedByName', width: 90 },
          ]}
        />
      </Modal>
    </Space>
  );
}
