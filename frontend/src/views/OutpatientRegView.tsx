import { useEffect, useState } from 'react';
import {
  Alert,
  Button,
  Card,
  Col,
  Descriptions,
  Form,
  Input,
  InputNumber,
  Modal,
  Popconfirm,
  Row,
  Select,
  Space,
  Table,
  Tag,
  Tooltip,
  message,
} from 'antd';
import { CreditCardOutlined, PlusOutlined, ReloadOutlined, SearchOutlined } from '@ant-design/icons';
import { apiFetch, DepartmentItem } from '../api/client';

const AGENT_URL = 'http://127.0.0.1:18180';
const AGENT_TOKEN = 'newhis-local-agent-dev-token';

interface PatientItem {
  id: number;
  mrn: string;
  name: string;
  gender: string;
  idCardNo: string | null;
  phone: string | null;
  defaultFeeType: string;
  ybPsnNo?: string | null;
  ybInsutype?: string | null;
  ybInsuplcAdmdvs?: string | null;
}

interface YbCardInfo {
  psnNo: string | null;
  insutype: string | null;
  insuplcAdmdvs: string | null;
  feeType: string;
  balance: number;
  certType: string;
  certNo: string;
}

interface WaitlistItem {
  id: number;
  regNo: string;
  patientId: number;
  mrn: string;
  patientName: string;
  gender: string;
  deptName: string;
  feeType: string;
  ybMdtrtId?: string | null;
  ybMedType?: string | null;
  regFee: number;
  regStatus: string;
  consultStatus: string;
  rowVersion: number;
  allowedActions: string[];
  disabledReasons: Record<string, string>;
}

export default function OutpatientRegView({ departments }: { departments: DepartmentItem[] }) {
  const [patQ, setPatQ] = useState('');
  const [patients, setPatients] = useState<PatientItem[]>([]);
  const [selectedPat, setSelectedPat] = useState<PatientItem | null>(null);
  const [waitlist, setWaitlist] = useState<WaitlistItem[]>([]);
  const [newPatOpen, setNewPatOpen] = useState(false);

  // 医保读卡状态
  const [certType, setCertType] = useState<'03' | '01' | '02'>('03');
  const [certNo, setCertNo] = useState('');
  const [readingCard, setReadingCard] = useState(false);
  const [ybCard, setYbCard] = useState<YbCardInfo | null>(null);

  const [regForm] = Form.useForm();
  const [patForm] = Form.useForm();
  const currentFeeType = Form.useWatch('feeType', regForm) as string | undefined;

  const searchPatients = async (q = patQ) => {
    const params = new URLSearchParams({ pageSize: '20' });
    if (q) params.set('q', q);
    setPatients(await apiFetch<PatientItem[]>(`/api/v1/patients?${params}`));
  };

  const loadWaitlist = async () => {
    const res = await apiFetch<{ items: WaitlistItem[] }>('/api/v1/outpatient/waitlist');
    setWaitlist(res.items);
  };

  useEffect(() => {
    void searchPatients('');
    void loadWaitlist();
  }, []);

  /**
   * 刷医保卡 / 医保电子凭证 / 身份证读卡（优先调本地硬件代理读卡器，再调后端 1101 查询参保信息并自动匹配或建档）
   */
  const handleReadYbCard = async () => {
    setReadingCard(true);
    try {
      let inputCertNo = certNo.trim();
      let cardSn = '';

      // 若未手动输入卡号/身份证号且选择了实体社保卡/身份证，尝试调用本机硬件代理读卡器
      if (!inputCertNo && (certType === '03' || certType === '02')) {
        try {
          const agentRes = await fetch(`${AGENT_URL}/command`, {
            method: 'POST',
            headers: {
              'Content-Type': 'application/json',
              'X-Agent-Token': AGENT_TOKEN,
            },
            body: JSON.stringify({
              requestId: crypto.randomUUID(),
              commandType: certType === '03' ? 'READ_YB_CARD' : 'READ_ID_CARD',
            }),
          });
          if (agentRes.ok) {
            const agentData = (await agentRes.json()) as {
              success?: boolean;
              data?: { idCardNo?: string; cardNo?: string; cardSn?: string };
            };
            if (agentData.success && agentData.data) {
              inputCertNo = agentData.data.idCardNo || agentData.data.cardNo || '';
              cardSn = agentData.data.cardSn || '';
            }
          }
        } catch {
          // 本地读卡器未接或代理未启动，继续使用选中患者的身份证号兜底
        }
      }

      if (!inputCertNo && selectedPat?.idCardNo) {
        inputCertNo = selectedPat.idCardNo;
      }

      if (!inputCertNo) {
        message.warning('请刷卡/扫码，或输入身份证号/医保卡号，或先点选左侧患者再点读卡');
        return;
      }

      const res = await apiFetch<{
        patientId: number | null;
        autoCreated: boolean;
        patient: PatientItem | null;
        psnNo: string | null;
        insutype: string | null;
        insuplcAdmdvs: string | null;
        feeType: string;
        balance: number;
      }>('/api/v1/integration/yb/read-card', {
        method: 'POST',
        body: JSON.stringify({
          requestId: crypto.randomUUID(),
          patientId: selectedPat && selectedPat.idCardNo === inputCertNo ? selectedPat.id : null,
          mdtrtCertType: certType,
          mdtrtCertNo: inputCertNo,
          cardSn,
        }),
      });

      setCertNo(inputCertNo);
      setYbCard({
        psnNo: res.psnNo,
        insutype: res.insutype,
        insuplcAdmdvs: res.insuplcAdmdvs,
        feeType: res.feeType || 'YB_LOCAL',
        balance: res.balance ?? 0,
        certType,
        certNo: inputCertNo,
      });

      if (res.patient) {
        setSelectedPat(res.patient);
        regForm.setFieldsValue({
          feeType: res.feeType || 'YB_LOCAL',
          ybMedType: '11',
        });
        if (res.autoCreated) {
          message.success(`读卡成功！已自动为 ${res.patient.name} 建立医保档案（${res.patient.mrn}）`);
          await searchPatients(res.patient.name);
        } else {
          message.success(`读卡成功！已自动选中患者：${res.patient.name}（个账余额 ¥${Number(res.balance ?? 0).toFixed(2)}）`);
        }
      } else {
        message.success(`医保 1101 读卡成功（人员编号 ${res.psnNo ?? '-'}）`);
      }
    } catch (e) {
      message.error(e instanceof Error ? e.message : '医保读卡失败');
    } finally {
      setReadingCard(false);
    }
  };

  const handleCreatePatient = async (values: Record<string, unknown>) => {
    try {
      const created = await apiFetch<{ id: number; mrn: string; name: string }>('/api/v1/patients', {
        method: 'POST',
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: JSON.stringify(values),
      });
      message.success(`患者建档成功：${created.name}（${created.mrn}）`);
      setNewPatOpen(false);
      patForm.resetFields();
      await searchPatients(created.name);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '建档失败');
    }
  };

  const handleRegister = async (values: {
    deptId: number;
    visitType: string;
    feeType: string;
    ybMedType?: string;
    regFee: number;
  }) => {
    if (!selectedPat) {
      message.warning('请先刷医保卡或在左侧选择一名患者');
      return;
    }
    try {
      const isYb = values.feeType.startsWith('YB_');
      const created = await apiFetch<{ regNo: string; ybMdtrtId?: string }>('/api/v1/outpatient/registrations', {
        method: 'POST',
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: JSON.stringify({
          patientId: selectedPat.id,
          deptId: values.deptId,
          visitType: values.visitType,
          feeType: values.feeType,
          regFee: values.regFee ?? 0,
          ybMedType: isYb ? values.ybMedType || '11' : null,
          ybInsutype: isYb ? ybCard?.insutype || selectedPat.ybInsutype || null : null,
          ybInsuplcAdmdvs: isYb ? ybCard?.insuplcAdmdvs || selectedPat.ybInsuplcAdmdvs || null : null,
        }),
      });
      message.success(
        created.ybMdtrtId
          ? `医保挂号成功：${created.regNo}（医保就诊ID：${created.ybMdtrtId}）`
          : `挂号成功：${created.regNo}`,
      );
      await loadWaitlist();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '挂号失败');
    }
  };

  const handleCancelReg = async (row: WaitlistItem) => {
    try {
      await apiFetch(`/api/v1/outpatient/registrations/${row.id}/cancel`, {
        method: 'POST',
        body: JSON.stringify({ reason: '挂号窗口退号', rowVersion: row.rowVersion }),
      });
      message.success(`已退号作废：${row.regNo}`);
      await loadWaitlist();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '退号失败');
    }
  };

  const clinicalDepts = departments.filter((d) => ['BOTH', 'OUTPATIENT'].includes(d.deptType));

  return (
    <Space direction="vertical" size={12} style={{ width: '100%' }}>
      {/* 医保卡 / 电子凭证 / 身份证 一键读卡条 */}
      <Card
        size="small"
        style={{ background: '#f0f7ff', borderColor: '#bae0ff' }}
        styles={{ body: { padding: '10px 14px' } }}
      >
        <Space wrap size={8} style={{ width: '100%', justifyContent: 'space-between' }}>
          <Space wrap size={8}>
            <Tag color="blue" style={{ fontSize: 13, padding: '2px 8px' }}>
              <CreditCardOutlined /> 医保刷卡 / 扫码挂号
            </Tag>
            <Select
              size="middle"
              style={{ width: 150 }}
              value={certType}
              onChange={(v) => setCertType(v)}
              options={[
                { value: '03', label: '实体社保卡 (03)' },
                { value: '01', label: '医保电子凭证 (01)' },
                { value: '02', label: '居民身份证 (02)' },
              ]}
            />
            <Input
              allowClear
              style={{ width: 260 }}
              placeholder="刷卡自动读取，或输入身份证/医保码"
              value={certNo}
              onChange={(e) => setCertNo(e.target.value)}
              onPressEnter={() => void handleReadYbCard()}
            />
            <Button
              type="primary"
              icon={<CreditCardOutlined />}
              loading={readingCard}
              onClick={() => void handleReadYbCard()}
            >
              刷医保卡读卡 (1101)
            </Button>
          </Space>
          {ybCard && (
            <Tag color="green" style={{ fontSize: 13, padding: '2px 10px' }}>
              已读卡 · {ybCard.insutype === 'EMPLOYEE' ? '职工医保' : ybCard.insutype === 'RESIDENT' ? '居民医保' : ybCard.insutype || '医保'} · 个账余额 ¥{Number(ybCard.balance).toFixed(2)}
            </Tag>
          )}
        </Space>
      </Card>

      <Row gutter={12}>
        <Col span={13}>
          <Card
            size="small"
            title="1. 患者检索与建档"
            extra={
              <Button size="small" type="primary" icon={<PlusOutlined />} onClick={() => setNewPatOpen(true)}>
                新建患者档案
              </Button>
            }
          >
            <Space style={{ marginBottom: 8 }}>
              <Input
                allowClear
                style={{ width: 280 }}
                prefix={<SearchOutlined />}
                placeholder="姓名 / 拼音码 / 病历号 / 身份证"
                value={patQ}
                onChange={(e) => setPatQ(e.target.value)}
                onPressEnter={() => void searchPatients(patQ)}
              />
              <Button onClick={() => void searchPatients(patQ)}>检索</Button>
            </Space>
            <Table
              size="small"
              rowKey="id"
              pagination={false}
              scroll={{ y: 240 }}
              dataSource={patients}
              onRow={(record) => ({
                onClick: () => {
                  setSelectedPat(record);
                  setYbCard(null);
                  if (record.idCardNo) setCertNo(record.idCardNo);
                  regForm.setFieldsValue({
                    feeType: record.defaultFeeType || 'SELF_PAY',
                    ybMedType: '11',
                  });
                },
                style: {
                  cursor: 'pointer',
                  background: selectedPat?.id === record.id ? '#e6f4ff' : undefined,
                },
              })}
              columns={[
                { title: '病历号', dataIndex: 'mrn', width: 120 },
                { title: '姓名', dataIndex: 'name', width: 90 },
                {
                  title: '性别',
                  dataIndex: 'gender',
                  width: 55,
                  render: (v: string) => (v === 'M' ? '男' : v === 'F' ? '女' : v || '未知'),
                },
                { title: '身份证号', dataIndex: 'idCardNo' },
                {
                  title: '默认费别',
                  dataIndex: 'defaultFeeType',
                  width: 95,
                  render: (v: string) => (
                    <Tag color={v?.startsWith('YB_') ? 'green' : 'default'}>
                      {v === 'YB_LOCAL' ? '本地医保' : v === 'YB_REMOTE' ? '异地医保' : '自费'}
                    </Tag>
                  ),
                },
              ]}
            />
          </Card>
        </Col>
        <Col span={11}>
          <Card size="small" title="2. 门诊挂号（支持刷医保卡 2201 登记与 0 元号）">
            <div style={{ marginBottom: 10 }}>
              当前选中患者：
              {selectedPat ? (
                <Tag color="blue">{`${selectedPat.name}（${selectedPat.mrn}）`}</Tag>
              ) : (
                <Tag color="default">未选择（请刷医保卡或点击左侧患者行）</Tag>
              )}
            </div>

            {ybCard && (
              <Alert
                type="success"
                showIcon
                style={{ marginBottom: 10, padding: '6px 10px' }}
                message={
                  <Descriptions size="small" column={2} style={{ margin: 0 }}>
                    <Descriptions.Item label="人员编号">{ybCard.psnNo || '-'}</Descriptions.Item>
                    <Descriptions.Item label="险种">
                      {ybCard.insutype === 'EMPLOYEE' ? '职工医保' : ybCard.insutype === 'RESIDENT' ? '居民医保' : ybCard.insutype || '-'}
                    </Descriptions.Item>
                    <Descriptions.Item label="参保地">{ybCard.insuplcAdmdvs || '-'}</Descriptions.Item>
                    <Descriptions.Item label="个账余额">
                      <strong style={{ color: '#1677ff' }}>¥{Number(ybCard.balance).toFixed(2)}</strong>
                    </Descriptions.Item>
                  </Descriptions>
                }
              />
            )}

            <Form
              form={regForm}
              layout="vertical"
              initialValues={{
                deptId: clinicalDepts[0]?.id,
                visitType: 'NORMAL',
                feeType: 'SELF_PAY',
                ybMedType: '11',
                regFee: 0,
              }}
              onFinish={handleRegister}
            >
              <Row gutter={8}>
                <Col span={12}>
                  <Form.Item label="挂号科室" name="deptId" rules={[{ required: true }]}>
                    <Select options={clinicalDepts.map((d) => ({ value: d.id, label: d.name }))} />
                  </Form.Item>
                </Col>
                <Col span={12}>
                  <Form.Item label="号别" name="visitType">
                    <Select
                      options={[
                        { value: 'NORMAL', label: '普通号' },
                        { value: 'EXPERT', label: '专家号' },
                      ]}
                    />
                  </Form.Item>
                </Col>
              </Row>
              <Row gutter={8}>
                <Col span={12}>
                  <Form.Item label="费别" name="feeType">
                    <Select
                      options={[
                        { value: 'SELF_PAY', label: '自费' },
                        { value: 'YB_LOCAL', label: '本地医保' },
                        { value: 'YB_REMOTE', label: '异地医保' },
                      ]}
                    />
                  </Form.Item>
                </Col>
                <Col span={12}>
                  <Form.Item label="挂号费（元，可填 0）" name="regFee">
                    <InputNumber min={0} step={1} precision={2} style={{ width: '100%' }} />
                  </Form.Item>
                </Col>
              </Row>
              {currentFeeType?.startsWith('YB_') && (
                <Form.Item label="医保医疗类别（2201 登记）" name="ybMedType">
                  <Select
                    options={[
                      { value: '11', label: '11 - 普通门诊' },
                      { value: '14', label: '14 - 门诊慢特病' },
                      { value: '12', label: '12 - 门诊急诊' },
                    ]}
                  />
                </Form.Item>
              )}
              <Button type="primary" htmlType="submit" block>
                {currentFeeType?.startsWith('YB_') ? '确认医保挂号（2201 登记）' : '确认挂号'}
              </Button>
            </Form>
          </Card>
        </Col>
      </Row>

      <Card
        size="small"
        title={`3. 挂号记录（${waitlist.length}）`}
        extra={
          <Button size="small" icon={<ReloadOutlined />} onClick={() => void loadWaitlist()}>
            刷新
          </Button>
        }
      >
        <Table
          size="small"
          rowKey="id"
          pagination={false}
          dataSource={waitlist}
          columns={[
            { title: '门诊流水号', dataIndex: 'regNo', width: 165 },
            { title: '患者', render: (_, r) => `${r.patientName} (${r.mrn})`, width: 170 },
            { title: '科室', dataIndex: 'deptName', width: 110 },
            {
              title: '费别 / 医保就诊ID',
              width: 210,
              render: (_, r) => (
                <Space size={4}>
                  <Tag color={r.feeType?.startsWith('YB_') ? 'green' : 'default'}>
                    {r.feeType === 'YB_LOCAL' ? '本地医保' : r.feeType === 'YB_REMOTE' ? '异地医保' : '自费'}
                  </Tag>
                  {r.ybMdtrtId && <Tag color="cyan">{r.ybMdtrtId}</Tag>}
                </Space>
              ),
            },
            { title: '挂号费', dataIndex: 'regFee', width: 80, render: (v: number) => `¥${Number(v).toFixed(2)}` },
            {
              title: '挂号状态',
              dataIndex: 'regStatus',
              width: 100,
              render: (v: string) => (
                <Tag color={v === 'REGISTERED' ? 'green' : 'default'}>
                  {v === 'REGISTERED' ? '已挂号' : v === 'CANCELLED' ? '已退号' : v}
                </Tag>
              ),
            },
            {
              title: '接诊状态',
              dataIndex: 'consultStatus',
              width: 110,
              render: (v: string) => (
                <Tag color={v === 'WAITING' ? 'orange' : v === 'IN_CONSULTATION' ? 'blue' : 'green'}>
                  {v === 'WAITING' ? '待接诊' : v === 'IN_CONSULTATION' ? '接诊中' : v === 'COMPLETED' ? '已完诊' : v}
                </Tag>
              ),
            },
            {
              title: '操作',
              width: 110,
              render: (_, r) => {
                const canCancel = r.allowedActions.includes('CANCEL');
                return canCancel ? (
                  <Popconfirm title="确认退号作废？" onConfirm={() => void handleCancelReg(r)}>
                    <Button size="small" danger>
                      退号作废
                    </Button>
                  </Popconfirm>
                ) : (
                  <Tooltip title={r.disabledReasons.CANCEL || '当前状态不可退号'}>
                    <Button size="small" disabled>
                      退号作废
                    </Button>
                  </Tooltip>
                );
              },
            },
          ]}
        />
      </Card>

      <Modal
        open={newPatOpen}
        title="新建患者档案"
        onCancel={() => setNewPatOpen(false)}
        onOk={() => patForm.submit()}
      >
        <Form form={patForm} layout="vertical" initialValues={{ gender: 'M', defaultFeeType: 'SELF_PAY' }} onFinish={handleCreatePatient}>
          <Row gutter={8}>
            <Col span={12}>
              <Form.Item label="姓名" name="name" rules={[{ required: true }]}>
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
                <Input />
              </Form.Item>
            </Col>
            <Col span={12}>
              <Form.Item label="联系电话" name="phone">
                <Input />
              </Form.Item>
            </Col>
          </Row>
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
    </Space>
  );
}
