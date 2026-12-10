import { useEffect, useState } from 'react';
import {
  Button,
  Card,
  Col,
  Descriptions,
  Form,
  Input,
  Modal,
  Row,
  Select,
  Space,
  Table,
  Tag,
  Typography,
  message,
} from 'antd';
import {
  CreditCardOutlined,
  EditOutlined,
  PlusOutlined,
  ReloadOutlined,
  SearchOutlined,
  UserAddOutlined,
} from '@ant-design/icons';
import { apiFetch } from '../api/client';

const { Text } = Typography;

const INSUTYPE_MAP: Record<string, string> = {
  '310': '职工基本医疗保险',
  '320': '公务员医疗补助',
  '330': '大额医疗费用补助',
  '340': '离休人员医疗保障',
  '390': '城乡居民基本医疗保险',
  '392': '城乡居民大病医疗保险',
  '410': '长期护理保险',
  '510': '生育保险',
  EMPLOYEE: '职工医保',
  RESIDENT: '居民医保',
};

const PSN_INSU_STAS_MAP: Record<string, { label: string; color: string }> = {
  '1': { label: '正常参保', color: 'green' },
  '2': { label: '暂停参保', color: 'red' },
  '3': { label: '终止参保', color: 'default' },
  '4': { label: '未参保', color: 'orange' },
};

export interface ArchivePatientItem {
  id: number;
  mrn: string;
  name: string;
  gender: string;
  birthDate?: string | null;
  idCardNo: string | null;
  phone: string | null;
  address?: string | null;
  defaultFeeType: string;
  ybPsnNo?: string | null;
  ybInsutype?: string | null;
  ybInsuplcAdmdvs?: string | null;
}

interface Yb1101ModalData {
  patientName: string;
  msgId: string;
  baseinfo: {
    psnNo: string | null;
    psnCertType: string | null;
    certno: string | null;
    psnName: string | null;
    gend: string | null;
    naty: string | null;
    brdy: string | null;
    age: string | null;
    expContent: string | null;
  } | null;
  insuinfo: Array<{
    balc: number;
    insutype: string | null;
    psnType: string | null;
    psnInsuStas: string | null;
    psnInsuDate: string | null;
    pausInsuDate: string | null;
    cvlservFlag: string | null;
    insuplcAdmdvs: string | null;
    empName: string | null;
  }>;
  idetinfo: Array<{
    psnIdetType: string | null;
    psnTypeLv: string | null;
    memo: string | null;
    begntime: string | null;
    endtime: string | null;
  }>;
}

function formatGend(v?: string | null) {
  if (v === '1' || v === 'M') return '男';
  if (v === '2' || v === 'F') return '女';
  return v || '-';
}

function calcAge(birthDate?: string | null) {
  if (!birthDate) return '-';
  const d = new Date(birthDate);
  if (Number.isNaN(d.getTime())) return '-';
  const now = new Date();
  let age = now.getFullYear() - d.getFullYear();
  const m = now.getMonth() - d.getMonth();
  if (m < 0 || (m === 0 && now.getDate() < d.getDate())) age -= 1;
  return age >= 0 ? `${age}岁` : '-';
}

function parseIdCardInfo(idCard: string): { birthDate?: string; gender?: 'M' | 'F' } {
  const s = idCard.trim();
  if (s.length !== 18) return {};
  const y = Number(s.slice(6, 10));
  const m = Number(s.slice(10, 12));
  const d = Number(s.slice(12, 14));
  const g = Number(s.slice(16, 17));
  if (Number.isNaN(y) || Number.isNaN(m) || Number.isNaN(d) || y < 1900 || m < 1 || m > 12 || d < 1 || d > 31) {
    return {};
  }
  return {
    birthDate: `${String(y).padStart(4, '0')}-${String(m).padStart(2, '0')}-${String(d).padStart(2, '0')}`,
    gender: Number.isNaN(g) ? undefined : g % 2 === 0 ? 'F' : 'M',
  };
}

export default function PatientArchiveView({
  onGoRegister,
}: {
  onGoRegister?: (patient: ArchivePatientItem) => void;
}) {
  const [query, setQuery] = useState('');
  const [loading, setLoading] = useState(false);
  const [patients, setPatients] = useState<ArchivePatientItem[]>([]);
  const [createOpen, setCreateOpen] = useState(false);
  const [editingPat, setEditingPat] = useState<ArchivePatientItem | null>(null);
  const [ybLoadingId, setYbLoadingId] = useState<number | null>(null);
  const [ybModalData, setYbModalData] = useState<Yb1101ModalData | null>(null);

  const [createForm] = Form.useForm();
  const [editForm] = Form.useForm();

  const loadPatients = async (q = query) => {
    setLoading(true);
    try {
      const params = new URLSearchParams({ pageSize: '50' });
      if (q.trim()) params.set('q', q.trim());
      setPatients(await apiFetch<ArchivePatientItem[]>(`/api/v1/patients?${params}`));
    } catch (e) {
      message.error(e instanceof Error ? e.message : '加载患者列表失败');
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void loadPatients('');
  }, []);

  const handleCreate = async (values: Record<string, unknown>) => {
    try {
      const created = await apiFetch<{ id: number; mrn: string; name: string }>('/api/v1/patients', {
        method: 'POST',
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: JSON.stringify(values),
      });
      message.success(`患者建档成功：${created.name}（${created.mrn}）`);
      setCreateOpen(false);
      createForm.resetFields();
      await loadPatients(created.name);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '建档失败');
    }
  };

  const handleEdit = async (values: { phone?: string; address?: string; birthDate?: string; defaultFeeType?: string }) => {
    if (!editingPat) return;
    try {
      await apiFetch(`/api/v1/patients/${editingPat.id}`, {
        method: 'PUT',
        body: JSON.stringify({
          phone: values.phone ?? '',
          address: values.address ?? '',
          birthDate: values.birthDate || null,
          defaultFeeType: values.defaultFeeType || null,
        }),
      });
      message.success(`已更新患者档案：${editingPat.name}`);
      setEditingPat(null);
      await loadPatients(query);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '更新失败');
    }
  };

  const handleQueryYb1101 = async (record: ArchivePatientItem) => {
    if (!record.idCardNo) {
      message.warning('该患者未登记身份证号，无法查询医保 1101');
      return;
    }
    setYbLoadingId(record.id);
    try {
      const res = await apiFetch<{
        msgId: string;
        baseinfo?: Yb1101ModalData['baseinfo'];
        insuinfo?: Yb1101ModalData['insuinfo'];
        idetinfo?: Yb1101ModalData['idetinfo'];
      }>('/api/v1/integration/yb/read-card', {
        method: 'POST',
        body: JSON.stringify({
          requestId: crypto.randomUUID(),
          patientId: record.id,
          mdtrtCertType: '02',
          mdtrtCertNo: record.idCardNo,
          psnName: record.name,
        }),
      });
      setYbModalData({
        patientName: record.name,
        msgId: res.msgId || '',
        baseinfo: res.baseinfo ?? null,
        insuinfo: res.insuinfo ?? [],
        idetinfo: res.idetinfo ?? [],
      });
      message.success(`已同步 ${record.name} 的最新医保 1101 档案信息`);
      await loadPatients(query);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '查询医保 1101 失败');
    } finally {
      setYbLoadingId(null);
    }
  };

  return (
    <Space direction="vertical" size={12} style={{ width: '100%' }}>
      <Card
        size="small"
        title={`患者检索与建档（当前显示 ${patients.length} 条）`}
        extra={
          <Space size={8} wrap>
            <Input
              allowClear
              style={{ width: 280 }}
              prefix={<SearchOutlined />}
              placeholder="姓名 / 拼音码 / 病历号 / 身份证号 / 电话"
              value={query}
              onChange={(e) => setQuery(e.target.value)}
              onPressEnter={() => void loadPatients(query)}
            />
            <Button icon={<SearchOutlined />} onClick={() => void loadPatients(query)}>
              检索
            </Button>
            <Button icon={<ReloadOutlined />} onClick={() => { setQuery(''); void loadPatients(''); }}>
              重置
            </Button>
            <Button type="primary" icon={<PlusOutlined />} onClick={() => setCreateOpen(true)}>
              新建患者档案
            </Button>
          </Space>
        }
      >
        <Table
          size="small"
          bordered
          rowKey="id"
          loading={loading}
          dataSource={patients}
          pagination={{ pageSize: 15, showSizeChanger: false }}
          scroll={{ x: 1220 }}
          columns={[
            { title: '病历号', dataIndex: 'mrn', width: 130 },
            { title: '姓名', dataIndex: 'name', width: 90 },
            { title: '性别', dataIndex: 'gender', width: 55, render: (v) => formatGend(v) },
            {
              title: '出生日期 / 年龄',
              width: 140,
              render: (_, r) =>
                r.birthDate ? `${r.birthDate.slice(0, 10)} (${calcAge(r.birthDate)})` : '-',
            },
            { title: '身份证号', dataIndex: 'idCardNo', width: 175, render: (v) => v || '-' },
            { title: '联系电话', dataIndex: 'phone', width: 120, render: (v) => v || '-' },
            { title: '现住址', dataIndex: 'address', width: 170, ellipsis: true, render: (v) => v || '-' },
            {
              title: '默认费别 / 险种',
              width: 175,
              render: (_, r) => (
                <Space size={4} wrap>
                  <Tag color={r.defaultFeeType?.startsWith('YB_') ? 'green' : 'default'}>
                    {r.defaultFeeType === 'YB_LOCAL' ? '本地医保' : r.defaultFeeType === 'YB_REMOTE' ? '异地医保' : '自费'}
                  </Tag>
                  {r.ybInsutype && <Tag color="blue">{INSUTYPE_MAP[r.ybInsutype] || r.ybInsutype}</Tag>}
                </Space>
              ),
            },
            {
              title: '医保人员编号 / 区划',
              width: 185,
              render: (_, r) =>
                r.ybPsnNo ? (
                  <Space size={4} wrap>
                    <span>{r.ybPsnNo}</span>
                    {r.ybInsuplcAdmdvs && <Tag>{r.ybInsuplcAdmdvs}</Tag>}
                  </Space>
                ) : (
                  '-'
                ),
            },
            {
              title: '操作',
              width: 235,
              fixed: 'right',
              render: (_, r) => (
                <Space size={4}>
                  <Button
                    size="small"
                    icon={<EditOutlined />}
                    onClick={() => {
                      setEditingPat(r);
                      editForm.setFieldsValue({
                        phone: r.phone ?? '',
                        address: r.address ?? '',
                        birthDate: r.birthDate ? r.birthDate.slice(0, 10) : '',
                        defaultFeeType: r.defaultFeeType || 'SELF_PAY',
                      });
                    }}
                  >
                    编辑
                  </Button>
                  <Button
                    size="small"
                    icon={<CreditCardOutlined />}
                    loading={ybLoadingId === r.id}
                    disabled={!r.idCardNo}
                    onClick={() => void handleQueryYb1101(r)}
                  >
                    查医保
                  </Button>
                  {onGoRegister && (
                    <Button
                      size="small"
                      type="primary"
                      ghost
                      icon={<UserAddOutlined />}
                      onClick={() => onGoRegister(r)}
                    >
                      去挂号
                    </Button>
                  )}
                </Space>
              ),
            },
          ]}
        />
      </Card>

      {/* 新建患者档案 */}
      <Modal
        open={createOpen}
        title="新建患者档案"
        onCancel={() => setCreateOpen(false)}
        onOk={() => createForm.submit()}
      >
        <Form
          form={createForm}
          layout="vertical"
          initialValues={{ gender: 'M', defaultFeeType: 'SELF_PAY' }}
          onFinish={handleCreate}
        >
          <Row gutter={8}>
            <Col span={12}>
              <Form.Item label="姓名" name="name" rules={[{ required: true, message: '请输入姓名' }]}>
                <Input />
              </Form.Item>
            </Col>
            <Col span={12}>
              <Form.Item label="性别" name="gender">
                <Select options={[{ value: 'M', label: '男' }, { value: 'F', label: '女' }]} />
              </Form.Item>
            </Col>
          </Row>
          <Row gutter={8}>
            <Col span={12}>
              <Form.Item label="身份证号" name="idCardNo">
                <Input
                  placeholder="输满18位自动识别性别和生日"
                  onChange={(e) => {
                    const parsed = parseIdCardInfo(e.target.value);
                    if (parsed.birthDate || parsed.gender) {
                      createForm.setFieldsValue({
                        ...(parsed.birthDate ? { birthDate: parsed.birthDate } : {}),
                        ...(parsed.gender ? { gender: parsed.gender } : {}),
                      });
                    }
                  }}
                />
              </Form.Item>
            </Col>
            <Col span={12}>
              <Form.Item label="出生日期" name="birthDate">
                <Input placeholder="YYYY-MM-DD" />
              </Form.Item>
            </Col>
          </Row>
          <Row gutter={8}>
            <Col span={12}>
              <Form.Item label="联系电话" name="phone">
                <Input />
              </Form.Item>
            </Col>
            <Col span={12}>
              <Form.Item label="默认费别" name="defaultFeeType">
                <Select
                  options={[
                    { value: 'SELF_PAY', label: '自费' },
                    { value: 'YB_LOCAL', label: '本地医保' },
                    { value: 'YB_REMOTE', label: '异地医保' },
                  ]}
                />
              </Form.Item>
            </Col>
          </Row>
          <Form.Item label="现住址" name="address">
            <Input />
          </Form.Item>
        </Form>
      </Modal>

      {/* 编辑患者档案 */}
      <Modal
        open={Boolean(editingPat)}
        title={`编辑患者档案：${editingPat?.name ?? ''}（${editingPat?.mrn ?? ''}）`}
        onCancel={() => setEditingPat(null)}
        onOk={() => editForm.submit()}
      >
        <Form form={editForm} layout="vertical" onFinish={handleEdit}>
          <Row gutter={8}>
            <Col span={12}>
              <Form.Item label="联系电话" name="phone">
                <Input />
              </Form.Item>
            </Col>
            <Col span={12}>
              <Form.Item label="出生日期" name="birthDate">
                <Input placeholder="YYYY-MM-DD" />
              </Form.Item>
            </Col>
          </Row>
          <Form.Item label="现住址" name="address">
            <Input />
          </Form.Item>
          <Form.Item label="默认费别" name="defaultFeeType">
            <Select
              options={[
                { value: 'SELF_PAY', label: '自费' },
                { value: 'YB_LOCAL', label: '本地医保' },
                { value: 'YB_REMOTE', label: '异地医保' },
              ]}
            />
          </Form.Item>
        </Form>
      </Modal>

      {/* 医保 1101 查询结果弹窗 */}
      <Modal
        open={Boolean(ybModalData)}
        width={920}
        title={`医保 1101 全量信息：${ybModalData?.patientName ?? ''}`}
        footer={
          <Button type="primary" onClick={() => setYbModalData(null)}>
            关闭
          </Button>
        }
        onCancel={() => setYbModalData(null)}
      >
        {ybModalData && (
          <Space direction="vertical" size={12} style={{ width: '100%' }}>
            <Descriptions size="small" bordered column={3}>
              <Descriptions.Item label="姓名">{ybModalData.baseinfo?.psnName || '-'}</Descriptions.Item>
              <Descriptions.Item label="性别">{formatGend(ybModalData.baseinfo?.gend)}</Descriptions.Item>
              <Descriptions.Item label="出生日期 / 年龄">
                {ybModalData.baseinfo?.brdy || '-'} {ybModalData.baseinfo?.age ? `(${ybModalData.baseinfo.age}岁)` : ''}
              </Descriptions.Item>
              <Descriptions.Item label="证件号码">{ybModalData.baseinfo?.certno || '-'}</Descriptions.Item>
              <Descriptions.Item label="人员编号">{ybModalData.baseinfo?.psnNo || '-'}</Descriptions.Item>
              <Descriptions.Item label="民族">{ybModalData.baseinfo?.naty || '-'}</Descriptions.Item>
            </Descriptions>

            <div>
              <Text strong>参保信息（{ybModalData.insuinfo.length} 条）</Text>
              <Table
                size="small"
                bordered
                pagination={false}
                style={{ marginTop: 6 }}
                rowKey={(_, i) => String(i)}
                dataSource={ybModalData.insuinfo}
                columns={[
                  {
                    title: '险种',
                    dataIndex: 'insutype',
                    render: (v) => (v ? `${INSUTYPE_MAP[v] || v} (${v})` : '-'),
                  },
                  {
                    title: '参保状态',
                    dataIndex: 'psnInsuStas',
                    render: (v) => {
                      const st = v ? PSN_INSU_STAS_MAP[v] : undefined;
                      return st ? <Tag color={st.color}>{st.label}</Tag> : v || '-';
                    },
                  },
                  {
                    title: '个账余额',
                    dataIndex: 'balc',
                    align: 'right',
                    render: (v) => `¥${Number(v ?? 0).toFixed(2)}`,
                  },
                  { title: '区划', dataIndex: 'insuplcAdmdvs', render: (v) => v || '-' },
                  { title: '单位名称', dataIndex: 'empName', render: (v) => v || '-' },
                  { title: '参保日期', dataIndex: 'psnInsuDate', render: (v) => v || '-' },
                ]}
              />
            </div>
          </Space>
        )}
      </Modal>
    </Space>
  );
}
