import { useEffect, useState } from 'react';
import {
  Alert,
  Button,
  Card,
  Checkbox,
  Col,
  Input,
  InputNumber,
  List,
  Popconfirm,
  Row,
  Select,
  Space,
  Table,
  Tag,
  Typography,
  message,
} from 'antd';
import { PlusOutlined, ReloadOutlined, ThunderboltOutlined } from '@ant-design/icons';
import { apiFetch } from '../api/client';

const { Text } = Typography;

interface AdmissionRow {
  id: number;
  admNo: string;
  patientName: string;
  mrn: string;
  bedNo: string | null;
  admitDiagName: string;
  status: string;
  rowVersion: number;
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
  status: string;
  rowVersion: number;
  allowedActions: string[];
}

interface DictOpt {
  value: number;
  label: string;
}

export default function InpatientDoctorView() {
  const [admissions, setAdmissions] = useState<AdmissionRow[]>([]);
  const [selectedAdm, setSelectedAdm] = useState<AdmissionRow | null>(null);
  const [orders, setOrders] = useState<OrderRow[]>([]);

  const [orderType, setOrderType] = useState<'LONG_TERM' | 'STAT'>('STAT');
  const [itemType, setItemType] = useState<'LAB' | 'EXAM' | 'DRUG' | 'TREATMENT' | 'TEXT_NOTE'>('LAB');
  const [textNote, setTextNote] = useState('');
  const [frequency, setFrequency] = useState('STAT');
  const [qty, setQty] = useState(1);
  const [asGroup, setAsGroup] = useState(false);
  const [opts, setOpts] = useState<DictOpt[]>([]);
  const [draft, setDraft] = useState<Array<{ key: string; orderType: string; itemType: string; itemId?: number; itemName: string; frequency: string; quantity: number }>>([]);
  const [templates, setTemplates] = useState<Array<{ id: number; name: string; items: Array<Record<string, unknown>> }>>([]);

  const loadAdmissions = async () => {
    const list = await apiFetch<AdmissionRow[]>('/api/v1/inpatient/admissions');
    setAdmissions(list);
    if (selectedAdm) {
      const u = list.find((x) => x.id === selectedAdm.id) ?? null;
      setSelectedAdm(u);
      if (u) setOrders(await apiFetch<OrderRow[]>(`/api/v1/inpatient/admissions/${u.id}/orders`));
    }
  };

  useEffect(() => {
    void loadAdmissions();
    void apiFetch<Array<{ id: number; name: string; items: Array<Record<string, unknown>> }>>('/api/v1/dict/order-templates')
      .then(setTemplates)
      .catch(() => {});
  }, []);

  const applyTemplateToOrders = async (tpl: { id: number; name: string; items: Array<Record<string, unknown>> }) => {
    const matched: Array<{ key: string; orderType: string; itemType: string; itemId?: number; itemName: string; frequency: string; quantity: number }> = [];
    for (const raw of tpl.items) {
      const name = String(raw.itemName || '');
      const t = String(raw.itemType || 'LAB').toUpperCase();
      const isDrug = t === 'DRUG' || t === 'HERBAL';
      const keyword = name.replace(/（.*）|\(.*\)/g, '').slice(0, 4);
      try {
        if (isDrug) {
          const res = await apiFetch<{ items: Array<{ id: number; name: string }> }>(`/api/v1/dict/drugs?q=${encodeURIComponent(keyword)}&pageSize=1`);
          if (res.items[0]) {
            matched.push({ key: crypto.randomUUID(), orderType: 'STAT', itemType: t, itemId: res.items[0].id, itemName: res.items[0].name, frequency: String(raw.frequency || 'QD'), quantity: Number(raw.quantity || 1) });
          }
        } else {
          const res = await apiFetch<{ items: Array<{ id: number; name: string }> }>(`/api/v1/dict/charge-items?q=${encodeURIComponent(keyword)}&pageSize=1`);
          if (res.items[0]) {
            matched.push({ key: crypto.randomUUID(), orderType: 'STAT', itemType: t, itemId: res.items[0].id, itemName: res.items[0].name, frequency: String(raw.frequency || 'STAT'), quantity: Number(raw.quantity || 1) });
          }
        }
      } catch {
        // skip
      }
    }
    if (matched.length === 0) {
      message.warning(`组套【${tpl.name}】未匹配到启用项目`);
      return;
    }
    setDraft((p) => [...p, ...matched]);
    message.success(`已一键载入组套【${tpl.name}】（${matched.length} 项）`);
  };

  const selectAdm = async (a: AdmissionRow) => {
    setSelectedAdm(a);
    setOrders(await apiFetch<OrderRow[]>(`/api/v1/inpatient/admissions/${a.id}/orders`));
  };

  const searchDict = async (q: string) => {
    if (!q.trim()) return;
    if (itemType === 'DRUG') {
      const res = await apiFetch<{ items: Array<{ id: number; name: string; spec: string | null }> }>(
        `/api/v1/dict/drugs?q=${encodeURIComponent(q)}&pageSize=15`,
      );
      setOpts(res.items.map((d) => ({ value: d.id, label: `${d.name} ${d.spec || ''}` })));
    } else {
      const res = await apiFetch<{ items: Array<{ id: number; name: string; unitPrice: number }> }>(
        `/api/v1/dict/charge-items?q=${encodeURIComponent(q)}&pageSize=15`,
      );
      setOpts(res.items.map((c) => ({ value: c.id, label: `${c.name} (¥${Number(c.unitPrice).toFixed(2)})` })));
    }
  };

  const addDraftItem = (itemId?: number) => {
    if (itemType === 'TEXT_NOTE') {
      if (!textNote.trim()) return;
      setDraft((p) => [...p, { key: crypto.randomUUID(), orderType, itemType: 'TEXT_NOTE', itemName: textNote.trim(), frequency, quantity: 1 }]);
      setTextNote('');
      return;
    }
    const found = opts.find((o) => o.value === itemId);
    if (!found) return;
    setDraft((p) => [...p, { key: crypto.randomUUID(), orderType, itemType, itemId: found.value, itemName: found.label, frequency, quantity: qty }]);
  };

  const handleSubmitOrders = async () => {
    if (!selectedAdm || draft.length === 0) return;
    try {
      const res = await apiFetch<{ createdCount: number; groupNo: number | null }>(
        `/api/v1/inpatient/admissions/${selectedAdm.id}/orders/batch`,
        {
          method: 'POST',
          body: JSON.stringify({
            asGroup,
            submitImmediately: true,
            items: draft.map((d) => ({
              orderType: d.orderType,
              itemType: d.itemType,
              itemId: d.itemId ?? null,
              itemName: d.itemName,
              frequency: d.frequency,
              route: 'IV',
              quantity: d.quantity,
            })),
          }),
        },
      );
      message.success(`已提交 ${res.createdCount} 条医嘱（自动进入护士站待审核队列，无需指定执行护士）`);
      setDraft([]);
      await loadAdmissions();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '提交医嘱失败');
    }
  };

  const handleStopOrder = async (o: OrderRow) => {
    try {
      await apiFetch(`/api/v1/inpatient/orders/${o.id}/stop`, {
        method: 'POST',
        body: JSON.stringify({ rowVersion: o.rowVersion }),
      });
      message.success('已下达停嘱，待护士确认');
      await loadAdmissions();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '停嘱失败');
    }
  };

  const handleOrderDischarge = async () => {
    if (!selectedAdm) return;
    try {
      await apiFetch(`/api/v1/inpatient/admissions/${selectedAdm.id}/order-discharge`, {
        method: 'POST',
        body: JSON.stringify({ rowVersion: selectedAdm.rowVersion }),
      });
      message.success('已开立出院通知（DISCHARGE_ORDERED），可通知收费室办理出院结算');
      await loadAdmissions();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '开立出院通知失败');
    }
  };

  return (
    <Row gutter={12}>
      <Col span={6}>
        <Card
          size="small"
          title="在院患者一览"
          extra={<Button size="small" icon={<ReloadOutlined />} onClick={() => void loadAdmissions()} />}
        >
          <List
            size="small"
            dataSource={admissions}
            renderItem={(a) => (
              <List.Item
                onClick={() => void selectAdm(a)}
                style={{
                  cursor: 'pointer',
                  padding: 8,
                  borderRadius: 4,
                  background: selectedAdm?.id === a.id ? '#e6f4ff' : undefined,
                }}
              >
                <Space direction="vertical" size={2} style={{ width: '100%' }}>
                  <Space style={{ justifyContent: 'space-between', width: '100%' }}>
                    <Text strong>{`${a.bedNo || '未分床'} ${a.patientName}`}</Text>
                    <Tag color={a.status === 'IN_WARD' ? 'green' : 'blue'}>{a.status}</Tag>
                  </Space>
                  <Text type="secondary" style={{ fontSize: 12 }}>{a.admNo} · {a.admitDiagName}</Text>
                </Space>
              </List.Item>
            )}
          />
        </Card>
      </Col>

      <Col span={18}>
        {!selectedAdm ? (
          <Card size="small">
            <Alert type="info" showIcon message="请在左侧选择一名住院患者开立长期/临时医嘱或办理出院通知" />
          </Card>
        ) : (
          <Space direction="vertical" size={10} style={{ width: '100%' }}>
            <Card
              size="small"
              style={{ background: '#f0f7ff', borderColor: '#91caff' }}
              bodyStyle={{ padding: '8px 12px' }}
            >
              <Space style={{ justifyContent: 'space-between', width: '100%' }}>
                <Space size={12}>
                  <Text strong>{selectedAdm.patientName}</Text>
                  <Tag>{selectedAdm.admNo}</Tag>
                  <Tag color="blue">{selectedAdm.bedNo || '未分床'}</Tag>
                  <Text type="secondary">诊断：{selectedAdm.admitDiagName}</Text>
                </Space>
                {selectedAdm.status === 'IN_WARD' && (
                  <Popconfirm title="确认开立出院通知（将校验所有长期医嘱是否已停嘱）？" onConfirm={() => void handleOrderDischarge()}>
                    <Button size="small" type="primary" danger>
                      开立出院通知
                    </Button>
                  </Popconfirm>
                )}
              </Space>
            </Card>

            <Card size="small" title="批量开立住院医嘱（不指定执行护士，提交即进入护士站待审核）">
              <Space direction="vertical" size={8} style={{ width: '100%' }}>
                {templates.length > 0 && (
                  <Space wrap size={6}>
                    <Text type="secondary"><ThunderboltOutlined /> 专科组套一键开单：</Text>
                    {templates.map((t) => (
                      <Button key={t.id} size="small" type="dashed" onClick={() => void applyTemplateToOrders(t)}>
                        {t.name}
                      </Button>
                    ))}
                  </Space>
                )}
                <Space wrap>
                  <Select
                    value={orderType}
                    onChange={(v) => { setOrderType(v); setFrequency(v === 'LONG_TERM' ? 'QD' : 'STAT'); }}
                    style={{ width: 100 }}
                    options={[{ value: 'LONG_TERM', label: '长期医嘱' }, { value: 'STAT', label: '临时医嘱' }]}
                  />
                  <Select
                    value={itemType}
                    onChange={(v) => { setItemType(v); setOpts([]); }}
                    style={{ width: 110 }}
                    options={[
                      { value: 'LAB', label: '检验项目' },
                      { value: 'EXAM', label: '内镜/检查' },
                      { value: 'DRUG', label: '西药/中药' },
                      { value: 'TREATMENT', label: '诊疗项目' },
                      { value: 'TEXT_NOTE', label: '文字嘱托' },
                    ]}
                  />
                  {itemType === 'TEXT_NOTE' ? (
                    <>
                      <Input style={{ width: 280 }} placeholder="如：流质饮食 / 陪护一人" value={textNote} onChange={(e) => setTextNote(e.target.value)} />
                      <Button onClick={() => addDraftItem()}>加入</Button>
                    </>
                  ) : (
                    <Select
                      showSearch
                      filterOption={false}
                      style={{ width: 320 }}
                      placeholder="输入拼音码或名称检索并加入"
                      onSearch={(v) => void searchDict(v)}
                      onSelect={(v) => addDraftItem(v as number)}
                      options={opts}
                    />
                  )}
                  <InputNumber min={1} value={qty} onChange={(v) => setQty(v ?? 1)} style={{ width: 70 }} />
                  <Checkbox checked={asGroup} onChange={(e) => setAsGroup(e.target.checked)}>
                    合并为同组医嘱
                  </Checkbox>
                </Space>

                {draft.length > 0 && (
                  <>
                    <Table
                      size="small"
                      rowKey="key"
                      pagination={false}
                      dataSource={draft}
                      columns={[
                        { title: '长/临', dataIndex: 'orderType', width: 95 },
                        { title: '类型', dataIndex: 'itemType', width: 95 },
                        { title: '项目内容', dataIndex: 'itemName' },
                        { title: '频次', dataIndex: 'frequency', width: 75 },
                        { title: '数量', dataIndex: 'quantity', width: 70 },
                      ]}
                    />
                    <Button type="primary" icon={<PlusOutlined />} onClick={() => void handleSubmitOrders()}>
                      提交至护士站待审核队列 ({draft.length})
                    </Button>
                  </>
                )}
              </Space>
            </Card>

            <Card size="small" title={`患者住院医嘱列表 (${orders.length})`}>
              <Table
                size="small"
                rowKey="id"
                pagination={false}
                dataSource={orders}
                columns={[
                  { title: '组号', dataIndex: 'groupNo', width: 75, render: (v: number | null) => (v ? <Tag color="purple">组{v}</Tag> : '-') },
                  { title: '长/临', dataIndex: 'orderType', width: 95 },
                  { title: '医嘱内容', dataIndex: 'itemName' },
                  { title: '频次', dataIndex: 'frequency', width: 70 },
                  { title: '状态', dataIndex: 'status', width: 120, render: (v: string) => <Tag color="blue">{v}</Tag> },
                  {
                    title: '操作',
                    width: 90,
                    render: (_, r) =>
                      r.allowedActions.includes('STOP') ? (
                        <Button size="small" danger onClick={() => void handleStopOrder(r)}>
                          停嘱
                        </Button>
                      ) : (
                        '-'
                      ),
                  },
                ]}
              />
            </Card>
          </Space>
        )}
      </Col>
    </Row>
  );
}
