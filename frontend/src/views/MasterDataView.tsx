import { useEffect, useState } from 'react';
import {
  Button,
  Card,
  Col,
  Input,
  Modal,
  Row,
  Select,
  Space,
  Statistic,
  Table,
  Tabs,
  Tag,
  Typography,
  message,
} from 'antd';
import { SearchOutlined, SettingOutlined } from '@ant-design/icons';
import { apiFetch } from '../api/client';
import OrgMaintenanceTab from './OrgMaintenanceTab';

const { Text } = Typography;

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

interface PagedResult<T> {
  total: number;
  page: number;
  pageSize: number;
  items: T[];
}

interface DrugItem {
  id: number;
  drugCode: string;
  name: string;
  pinyinCode: string | null;
  drugCategory: string;
  spec: string | null;
  packUnit: string;
  baseUnit: string;
  packRatio: number;
  retailPrice: number;
  mrFeeCategory: string;
  isAntibiotic: boolean;
}

interface ChargeItem {
  id: number;
  itemCode: string;
  name: string;
  pinyinCode: string | null;
  itemCategory: string;
  unit: string;
  unitPrice: number;
  mrFeeCategory: string;
  defaultExecDeptName: string | null;
}

interface OrderTemplateItem {
  id: number;
  name: string;
  pinyinCode: string | null;
  scope: string;
  deptName: string | null;
  items: Array<Record<string, unknown>>;
}

interface YbMappingItem {
  id: number;
  localType: string;
  localCode: string;
  ybCode: string;
  ybName: string;
  ybLevel: string | null;
  effectiveFrom: string;
}

interface SysConfigItem {
  configKey: string;
  configValue: string;
  description: string | null;
}

export default function MasterDataView() {
  const [summary, setSummary] = useState<DictSummary | null>(null);

  const [drugQ, setDrugQ] = useState('');
  const [drugCat, setDrugCat] = useState<string | undefined>();
  const [drugPage, setDrugPage] = useState(1);
  const [drugData, setDrugData] = useState<PagedResult<DrugItem>>({ total: 0, page: 1, pageSize: 20, items: [] });
  const [drugLoading, setDrugLoading] = useState(false);

  const [itemQ, setItemQ] = useState('');
  const [itemCat, setItemCat] = useState<string | undefined>();
  const [itemPage, setItemPage] = useState(1);
  const [itemData, setItemData] = useState<PagedResult<ChargeItem>>({ total: 0, page: 1, pageSize: 20, items: [] });
  const [itemLoading, setItemLoading] = useState(false);

  const [templates, setTemplates] = useState<OrderTemplateItem[]>([]);
  const [ybQ, setYbQ] = useState('');
  const [ybPage, setYbPage] = useState(1);
  const [ybData, setYbData] = useState<PagedResult<YbMappingItem>>({ total: 0, page: 1, pageSize: 20, items: [] });
  const [configs, setConfigs] = useState<SysConfigItem[]>([]);

  const [editingCfg, setEditingCfg] = useState<SysConfigItem | null>(null);
  const [editingCfgVal, setEditingCfgVal] = useState('');

  const loadSummary = async () => {
    const s = await apiFetch<DictSummary>('/api/v1/dict/summary');
    setSummary(s);
  };

  const loadDrugs = async (q = drugQ, cat = drugCat, page = drugPage) => {
    setDrugLoading(true);
    try {
      const params = new URLSearchParams({ page: String(page), pageSize: '20' });
      if (q) params.set('q', q);
      if (cat) params.set('category', cat);
      setDrugData(await apiFetch<PagedResult<DrugItem>>(`/api/v1/dict/drugs?${params}`));
    } finally {
      setDrugLoading(false);
    }
  };

  const loadChargeItems = async (q = itemQ, cat = itemCat, page = itemPage) => {
    setItemLoading(true);
    try {
      const params = new URLSearchParams({ page: String(page), pageSize: '20' });
      if (q) params.set('q', q);
      if (cat) params.set('category', cat);
      setItemData(await apiFetch<PagedResult<ChargeItem>>(`/api/v1/dict/charge-items?${params}`));
    } finally {
      setItemLoading(false);
    }
  };

  const loadTemplates = async () => {
    setTemplates(await apiFetch<OrderTemplateItem[]>('/api/v1/dict/order-templates'));
  };

  const loadYb = async (q = ybQ, page = ybPage) => {
    const params = new URLSearchParams({ page: String(page), pageSize: '20' });
    if (q) params.set('q', q);
    setYbData(await apiFetch<PagedResult<YbMappingItem>>(`/api/v1/dict/yb-mappings?${params}`));
  };

  const loadConfigs = async () => {
    setConfigs(await apiFetch<SysConfigItem[]>('/api/v1/sys/configs'));
  };

  useEffect(() => {
    void loadSummary();
    void loadDrugs('', undefined, 1);
    void loadChargeItems('', undefined, 1);
    void loadTemplates();
    void loadYb('', 1);
    void loadConfigs();
  }, []);

  const handleSaveConfig = async () => {
    if (!editingCfg) return;
    await apiFetch(`/api/v1/sys/configs/${encodeURIComponent(editingCfg.configKey)}`, {
      method: 'PUT',
      body: JSON.stringify({ configValue: editingCfgVal, description: editingCfg.description }),
    });
    message.success(`参数 ${editingCfg.configKey} 已更新`);
    setEditingCfg(null);
    await loadConfigs();
  };

  return (
    <Space direction="vertical" size={12} style={{ width: '100%' }}>
      {summary && (
        <Row gutter={8}>
          <Col span={3}><Card size="small"><Statistic title="科室" value={summary.deptCount} /></Card></Col>
          <Col span={3}><Card size="small"><Statistic title="员工" value={summary.staffCount} /></Card></Col>
          <Col span={3}><Card size="small"><Statistic title="药品字典" value={summary.drugCount} /></Card></Col>
          <Col span={3}><Card size="small"><Statistic title="诊疗项目" value={summary.chargeItemCount} /></Card></Col>
          <Col span={3}><Card size="small"><Statistic title="医保对照" value={summary.ybMappingCount} /></Card></Col>
          <Col span={3}><Card size="small"><Statistic title="专科组套" value={summary.templateCount} /></Card></Col>
          <Col span={3}><Card size="small"><Statistic title="患者主索引" value={summary.patientCount} /></Card></Col>
          <Col span={3}><Card size="small"><Statistic title="期初库存批" value={summary.stockBatchCount} /></Card></Col>
        </Row>
      )}

      <Card size="small">
        <Tabs
          items={[
            {
              key: 'org',
              label: '科室 / 病区 / 员工维护',
              children: <OrgMaintenanceTab />,
            },
            {
              key: 'drugs',
              label: `药品字典 (${drugData.total})`,
              children: (
                <Space direction="vertical" size={8} style={{ width: '100%' }}>
                  <Space>
                    <Input
                      allowClear
                      style={{ width: 260 }}
                      prefix={<SearchOutlined />}
                      placeholder="按药品名/拼音码/编码秒搜"
                      value={drugQ}
                      onChange={(e) => setDrugQ(e.target.value)}
                      onPressEnter={() => { setDrugPage(1); void loadDrugs(drugQ, drugCat, 1); }}
                    />
                    <Select
                      allowClear
                      style={{ width: 140 }}
                      placeholder="药品分类"
                      value={drugCat}
                      onChange={(v) => { setDrugCat(v); setDrugPage(1); void loadDrugs(drugQ, v, 1); }}
                      options={[
                        { value: 'WESTERN', label: '西药' },
                        { value: 'PATENT_TCM', label: '中成药' },
                        { value: 'HERBAL', label: '中药饮片' },
                      ]}
                    />
                    <Button type="primary" onClick={() => { setDrugPage(1); void loadDrugs(drugQ, drugCat, 1); }}>
                      查询
                    </Button>
                  </Space>
                  <Table
                    size="small"
                    rowKey="id"
                    loading={drugLoading}
                    dataSource={drugData.items}
                    pagination={{
                      current: drugPage,
                      pageSize: 20,
                      total: drugData.total,
                      showSizeChanger: false,
                      onChange: (p) => { setDrugPage(p); void loadDrugs(drugQ, drugCat, p); },
                    }}
                    columns={[
                      { title: '编码', dataIndex: 'drugCode', width: 110 },
                      { title: '药品名称', dataIndex: 'name' },
                      { title: '拼音码', dataIndex: 'pinyinCode', width: 100 },
                      { title: '规格', dataIndex: 'spec', width: 140 },
                      { title: '单位/换算', render: (_, r) => `${r.baseUnit} (${r.packRatio})`, width: 100 },
                      { title: '零售价', dataIndex: 'retailPrice', width: 90, render: (v: number) => `¥${Number(v).toFixed(4)}` },
                      { title: '病案分类', dataIndex: 'mrFeeCategory', width: 120, render: (v: string) => <Tag color="blue">{v}</Tag> },
                      { title: '抗菌药', dataIndex: 'isAntibiotic', width: 70, render: (v: boolean) => (v ? <Tag color="red">是</Tag> : '-') },
                    ]}
                  />
                </Space>
              ),
            },
            {
              key: 'chargeItems',
              label: `诊疗收费项 (${itemData.total})`,
              children: (
                <Space direction="vertical" size={8} style={{ width: '100%' }}>
                  <Space>
                    <Input
                      allowClear
                      style={{ width: 260 }}
                      prefix={<SearchOutlined />}
                      placeholder="按项目名/拼音码/编码检索"
                      value={itemQ}
                      onChange={(e) => setItemQ(e.target.value)}
                      onPressEnter={() => { setItemPage(1); void loadChargeItems(itemQ, itemCat, 1); }}
                    />
                    <Select
                      allowClear
                      style={{ width: 140 }}
                      placeholder="项目类别"
                      value={itemCat}
                      onChange={(v) => { setItemCat(v); setItemPage(1); void loadChargeItems(itemQ, v, 1); }}
                      options={[
                        { value: 'LAB', label: '检验' },
                        { value: 'EXAM', label: '检查' },
                        { value: 'TREATMENT', label: '治疗' },
                        { value: 'NURSING', label: '护理' },
                        { value: 'BED', label: '床位' },
                        { value: 'MATERIAL', label: '耗材' },
                        { value: 'REGISTRATION', label: '诊察/挂号' },
                      ]}
                    />
                    <Button type="primary" onClick={() => { setItemPage(1); void loadChargeItems(itemQ, itemCat, 1); }}>
                      查询
                    </Button>
                  </Space>
                  <Table
                    size="small"
                    rowKey="id"
                    loading={itemLoading}
                    dataSource={itemData.items}
                    pagination={{
                      current: itemPage,
                      pageSize: 20,
                      total: itemData.total,
                      showSizeChanger: false,
                      onChange: (p) => { setItemPage(p); void loadChargeItems(itemQ, itemCat, p); },
                    }}
                    columns={[
                      { title: '编码', dataIndex: 'itemCode', width: 120 },
                      { title: '项目名称', dataIndex: 'name' },
                      { title: '拼音码', dataIndex: 'pinyinCode', width: 100 },
                      { title: '类别', dataIndex: 'itemCategory', width: 100, render: (v: string) => <Tag>{v}</Tag> },
                      { title: '单位', dataIndex: 'unit', width: 65 },
                      { title: '单价', dataIndex: 'unitPrice', width: 90, render: (v: number) => `¥${Number(v).toFixed(2)}` },
                      { title: '病案分类', dataIndex: 'mrFeeCategory', width: 140, render: (v: string) => <Tag color="geekblue">{v}</Tag> },
                      { title: '默认执行科室', dataIndex: 'defaultExecDeptName', width: 120 },
                    ]}
                  />
                </Space>
              ),
            },
            {
              key: 'templates',
              label: `专科组套模板 (${templates.length})`,
              children: (
                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={templates}
                  columns={[
                    { title: '组套名称', dataIndex: 'name', width: 280 },
                    { title: '拼音码', dataIndex: 'pinyinCode', width: 130 },
                    { title: '范围', dataIndex: 'scope', width: 90, render: (v: string) => <Tag color="green">{v}</Tag> },
                    { title: '归属科室', dataIndex: 'deptName', width: 110 },
                    {
                      title: '明细项目',
                      render: (_, r) => (
                        <Space wrap size={4}>
                          {r.items.map((it, idx) => (
                            <Tag key={idx}>{String(it.itemName ?? '')}</Tag>
                          ))}
                        </Space>
                      ),
                    },
                  ]}
                />
              ),
            },
            {
              key: 'yb',
              label: `医保目录对照 (${ybData.total})`,
              children: (
                <Space direction="vertical" size={8} style={{ width: '100%' }}>
                  <Space>
                    <Input
                      allowClear
                      style={{ width: 280 }}
                      prefix={<SearchOutlined />}
                      placeholder="按本地编码/医保编码/医保名称检索"
                      value={ybQ}
                      onChange={(e) => setYbQ(e.target.value)}
                      onPressEnter={() => { setYbPage(1); void loadYb(ybQ, 1); }}
                    />
                    <Button type="primary" onClick={() => { setYbPage(1); void loadYb(ybQ, 1); }}>
                      查询
                    </Button>
                  </Space>
                  <Table
                    size="small"
                    rowKey="id"
                    dataSource={ybData.items}
                    pagination={{
                      current: ybPage,
                      pageSize: 20,
                      total: ybData.total,
                      showSizeChanger: false,
                      onChange: (p) => { setYbPage(p); void loadYb(ybQ, p); },
                    }}
                    columns={[
                      { title: '类型', dataIndex: 'localType', width: 110 },
                      { title: '本地编码', dataIndex: 'localCode', width: 140 },
                      { title: '国家医保编码', dataIndex: 'ybCode', width: 200 },
                      { title: '医保目录名称', dataIndex: 'ybName' },
                      {
                        title: '等级',
                        dataIndex: 'ybLevel',
                        width: 80,
                        render: (v: string | null) =>
                          v ? <Tag color={v === '甲类' ? 'green' : v === '乙类' ? 'orange' : 'default'}>{v}</Tag> : '-',
                      },
                    ]}
                  />
                </Space>
              ),
            },
            {
              key: 'configs',
              label: `系统参数 (${configs.length})`,
              children: (
                <Table
                  size="small"
                  rowKey="configKey"
                  pagination={false}
                  dataSource={configs}
                  columns={[
                    { title: '参数键', dataIndex: 'configKey', width: 240, render: (v: string) => <Text code>{v}</Text> },
                    { title: '当前值', dataIndex: 'configValue', width: 160, render: (v: string) => <Tag color="blue">{v}</Tag> },
                    { title: '说明', dataIndex: 'description' },
                    {
                      title: '操作',
                      width: 90,
                      render: (_, r) => (
                        <Button
                          size="small"
                          icon={<SettingOutlined />}
                          onClick={() => { setEditingCfg(r); setEditingCfgVal(r.configValue); }}
                        >
                          修改
                        </Button>
                      ),
                    },
                  ]}
                />
              ),
            },
          ]}
        />
      </Card>

      <Modal
        open={Boolean(editingCfg)}
        title={`修改系统参数：${editingCfg?.configKey ?? ''}`}
        onCancel={() => setEditingCfg(null)}
        onOk={handleSaveConfig}
      >
        <Space direction="vertical" style={{ width: '100%' }}>
          <Text type="secondary">{editingCfg?.description}</Text>
          <Input value={editingCfgVal} onChange={(e) => setEditingCfgVal(e.target.value)} />
        </Space>
      </Modal>
    </Space>
  );
}
