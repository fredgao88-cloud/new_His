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
  Row,
  Select,
  Space,
  Table,
  Tabs,
  Tag,
  Typography,
  message,
} from 'antd';
import { CloudUploadOutlined, FileTextOutlined, LineChartOutlined, PrinterOutlined, ReloadOutlined, SaveOutlined } from '@ant-design/icons';
import { apiFetch } from '../api/client';
import { printEmrDocument } from '../utils/clinicalPrint';

const { Text } = Typography;

interface AdmissionRow {
  id: number;
  admNo: string;
  patientId: number;
  patientName: string;
  mrn: string;
  bedNo: string | null;
  status: string;
}

interface EmrDocRow {
  id: number;
  docType: string;
  title: string;
  status: string;
  currentVersion: number;
  authorName: string | null;
  signedAt: string | null;
  rowVersion: number;
  contentJson: Record<string, unknown>;
}

interface VitalRow {
  id: number;
  recordDate: string;
  timeSlot: string;
  hospDay: number;
  temperature: number | null;
  pulse: number | null;
  respiration: number | null;
  bpSystolic: number | null;
  bpDiastolic: number | null;
  stoolCount: string | null;
  urineMl: number | null;
  recordedByName: string | null;
  rowVersion: number;
}

const DOC_TYPES = [
  { value: 'ADMIT_RECORD', label: '入院记录' },
  { value: 'FIRST_COURSE', label: '首次病程记录' },
  { value: 'DAILY_COURSE', label: '日常病程记录' },
  { value: 'DISCHARGE_SUMMARY', label: '出院记录' },
  { value: 'COMM_RECORD', label: '入院医患沟通记录' },
  { value: 'MEDICAL_RECORD_HOME', label: '住院病案首页（4101A 数据源）' },
];

export default function EmrWorkbenchView() {
  const [admissions, setAdmissions] = useState<AdmissionRow[]>([]);
  const [selectedAdm, setSelectedAdm] = useState<AdmissionRow | null>(null);
  const [docs, setDocs] = useState<EmrDocRow[]>([]);
  const [vitals, setVitals] = useState<VitalRow[]>([]);
  const [docType, setDocType] = useState<string>('ADMIT_RECORD');
  const [activeDoc, setActiveDoc] = useState<EmrDocRow | null>(null);
  const [autoFillData, setAutoFillData] = useState<Record<string, unknown> | null>(null);
  const [docForm] = Form.useForm();
  const [vitalForm] = Form.useForm();

  const loadAdmissions = async () => {
    const list = await apiFetch<AdmissionRow[]>('/api/v1/inpatient/admissions');
    setAdmissions(list);
    if (!selectedAdm && list.length > 0) {
      await selectAdmission(list[0]);
    }
  };

  const selectAdmission = async (adm: AdmissionRow) => {
    setSelectedAdm(adm);
    setActiveDoc(null);
    setAutoFillData(null);
    const [d, v] = await Promise.all([
      apiFetch<EmrDocRow[]>(`/api/v1/emr/documents?admissionId=${adm.id}`),
      apiFetch<VitalRow[]>(`/api/v1/emr/admissions/${adm.id}/vitals`),
    ]);
    setDocs(d);
    setVitals(v);
  };

  useEffect(() => {
    void loadAdmissions();
  }, []);

  const handleEditDoc = (doc: EmrDocRow) => {
    setActiveDoc(doc);
    setDocType(doc.docType);
    docForm.setFieldsValue(doc.contentJson);
  };

  const handleSaveDoc = async (signAfter = false) => {
    if (!selectedAdm) return;
    const values = docForm.getFieldsValue();
    const content = autoFillData && docType === 'MEDICAL_RECORD_HOME' ? { ...autoFillData, ...values } : values;
    const title = DOC_TYPES.find((t) => t.value === docType)?.label ?? docType;

    try {
      let docId = activeDoc?.id;
      let rowVer = activeDoc?.rowVersion ?? 1;

      if (!docId) {
        const created = await apiFetch<{ documentId: number; rowVersion: number }>('/api/v1/emr/documents', {
          method: 'POST',
          body: JSON.stringify({
            scene: 'INPATIENT',
            patientId: selectedAdm.patientId,
            admissionId: selectedAdm.id,
            docType,
            title,
            contentJson: content,
          }),
        });
        docId = created.documentId;
        rowVer = created.rowVersion;
      } else {
        const updated = await apiFetch<{ documentId: number; rowVersion: number }>(`/api/v1/emr/documents/${docId}`, {
          method: 'PUT',
          body: JSON.stringify({ contentJson: content, rowVersion: rowVer }),
        });
        rowVer = updated.rowVersion;
      }

      if (signAfter && docId) {
        await apiFetch(`/api/v1/emr/documents/${docId}/sign`, {
          method: 'POST',
          body: JSON.stringify({
            rowVersion: rowVer,
            contentHtml: `<h3>${title}</h3><pre>${JSON.stringify(content, null, 2)}</pre>`,
          }),
        });
        message.success(`${title}已签名锁定并固化打印快照`);
      } else {
        message.success(`${title}草稿已保存`);
      }
      await selectAdmission(selectedAdm);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '保存文书失败');
    }
  };

  const handleAutoFillHome = async () => {
    if (!selectedAdm) return;
    try {
      const data = await apiFetch<Record<string, unknown>>(
        `/api/v1/emr/admissions/${selectedAdm.id}/medical-record-home/auto-fill`,
        { method: 'POST' },
      );
      setAutoFillData(data);
      message.success('已自动汇总 24 项住院费用与 LIS 乙肝/丙肝/HIV 结果');
    } catch (e) {
      message.error(e instanceof Error ? e.message : '自动汇总失败');
    }
  };

  const handleUpload4101A = async () => {
    if (!selectedAdm) return;
    try {
      const res = await apiFetch<{ msgId: string; feeCategoryCount: number }>('/api/v1/integration/yb/upload-4101a', {
        method: 'POST',
        body: JSON.stringify({ admissionId: selectedAdm.id }),
      });
      message.success(`医保 4101A 结算清单上传成功：${res.msgId}（${res.feeCategoryCount} 类费用）`);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '4101A 上传失败');
    }
  };

  const handleSaveVital = async (values: Record<string, unknown>) => {
    if (!selectedAdm) return;
    try {
      await apiFetch(`/api/v1/emr/admissions/${selectedAdm.id}/vitals`, {
        method: 'PUT',
        body: JSON.stringify({
          recordDate: new Date().toISOString().slice(0, 10),
          timeSlot: values.timeSlot,
          hospDay: values.hospDay,
          temperature: values.temperature,
          pulse: values.pulse,
          respiration: values.respiration,
          bpSystolic: values.bpSystolic,
          bpDiastolic: values.bpDiastolic,
          stoolCount: values.stoolCount,
          urineMl: values.urineMl,
        }),
      });
      message.success('体温单记录已保存');
      await selectAdmission(selectedAdm);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '体温单保存失败');
    }
  };

  // 轻量临床三测单 SVG 折线图（体温 35~41℃ 红线 + 脉搏 40~160 蓝线）
  const renderVitalsSvg = () => {
    const pts = vitals.filter((v) => v.temperature !== null || v.pulse !== null);
    if (pts.length === 0) {
      return <Alert type="info" message="暂无体温/脉搏记录，请在下方录入后自动绘制三测单曲线" />;
    }
    const width = 680;
    const height = 200;
    const padX = 45;
    const padY = 20;
    const stepX = pts.length > 1 ? (width - padX * 2) / (pts.length - 1) : 0;

    const tempY = (t: number) => height - padY - ((Math.min(41, Math.max(35, t)) - 35) / 6) * (height - padY * 2);
    const pulseY = (p: number) => height - padY - ((Math.min(160, Math.max(40, p)) - 40) / 120) * (height - padY * 2);

    const tempPoints = pts
      .map((v, i) => (v.temperature !== null ? `${padX + i * stepX},${tempY(Number(v.temperature))}` : null))
      .filter(Boolean)
      .join(' ');
    const pulsePoints = pts
      .map((v, i) => (v.pulse !== null ? `${padX + i * stepX},${pulseY(Number(v.pulse))}` : null))
      .filter(Boolean)
      .join(' ');

    return (
      <svg width="100%" viewBox={`0 0 ${width} ${height}`} style={{ background: '#fff', border: '1px solid #e5e7eb', borderRadius: 4 }}>
        {/* 37℃ 基准参考线 */}
        <line x1={padX} y1={tempY(37)} x2={width - padX} y2={tempY(37)} stroke="#ffccc7" strokeDasharray="4 4" />
        <text x={8} y={tempY(37) + 4} fontSize={10} fill="#cf1322">37℃</text>
        <text x={8} y={tempY(40) + 4} fontSize={10} fill="#8c8c8c">40℃</text>
        <text x={8} y={tempY(35) + 4} fontSize={10} fill="#8c8c8c">35℃</text>

        {tempPoints && <polyline fill="none" stroke="#cf1322" strokeWidth="2" points={tempPoints} />}
        {pulsePoints && <polyline fill="none" stroke="#1677ff" strokeWidth="2" points={pulsePoints} />}

        {pts.map((v, i) => {
          const x = padX + i * stepX;
          return (
            <g key={v.id}>
              {v.temperature !== null && <circle cx={x} cy={tempY(Number(v.temperature))} r={3.5} fill="#cf1322" />}
              {v.pulse !== null && <circle cx={x} cy={pulseY(Number(v.pulse))} r={3.5} fill="#1677ff" />}
              <text x={x - 16} y={height - 4} fontSize={9} fill="#595959">{v.timeSlot}</text>
            </g>
          );
        })}
      </svg>
    );
  };

  return (
    <Card
      size="small"
      title="核心电子病历文书（9 份在用文书）、独立体温单与病案首页 4101A"
      extra={
        <Space>
          <Select
            style={{ width: 280 }}
            value={selectedAdm?.id}
            placeholder="选择住院患者"
            onChange={(id) => {
              const found = admissions.find((a) => a.id === id);
              if (found) void selectAdmission(found);
            }}
            options={admissions.map((a) => ({
              value: a.id,
              label: `${a.bedNo || '未分床'} · ${a.patientName} (${a.admNo}) [${a.status}]`,
            }))}
          />
          <Button size="small" icon={<ReloadOutlined />} onClick={() => void loadAdmissions()}>
            刷新
          </Button>
        </Space>
      }
    >
      <Tabs
        items={[
          {
            key: 'docs',
            label: (
              <span>
                <FileTextOutlined /> 住院结构化文书与病案首页 ({docs.length})
              </span>
            ),
            children: (
              <Row gutter={12}>
                <Col span={8}>
                  <Space direction="vertical" size={8} style={{ width: '100%' }}>
                    <Space>
                      <Select
                        style={{ width: 210 }}
                        value={docType}
                        onChange={(v) => { setDocType(v); setActiveDoc(null); docForm.resetFields(); }}
                        options={DOC_TYPES}
                      />
                      <Button size="small" onClick={() => { setActiveDoc(null); docForm.resetFields(); }}>
                        新建文书
                      </Button>
                    </Space>
                    <Table
                      size="small"
                      rowKey="id"
                      pagination={false}
                      dataSource={docs}
                      onRow={(r) => ({ onClick: () => handleEditDoc(r), style: { cursor: 'pointer' } })}
                      columns={[
                        { title: '文书', dataIndex: 'title' },
                        { title: '版本', dataIndex: 'currentVersion', width: 55, render: (v: number) => `v${v}` },
                        { title: '状态', dataIndex: 'status', width: 85, render: (v: string) => <Tag color={v === 'SIGNED' ? 'green' : 'blue'}>{v}</Tag> },
                      ]}
                    />
                  </Space>
                </Col>
                <Col span={16}>
                  <Space direction="vertical" size={10} style={{ width: '100%' }}>
                    {docType === 'MEDICAL_RECORD_HOME' && (
                      <Space wrap>
                        <Button type="primary" onClick={() => void handleAutoFillHome()}>
                          一键自动汇总 24 项费用与 LIS 传染病结果
                        </Button>
                        <Button icon={<CloudUploadOutlined />} onClick={() => void handleUpload4101A()}>
                          触发医保 4101A 结算清单上传
                        </Button>
                      </Space>
                    )}

                    {autoFillData && docType === 'MEDICAL_RECORD_HOME' && (
                      <Card size="small" style={{ background: '#f6ffed', borderColor: '#b7eb8f' }}>
                        <Descriptions size="small" column={3} title="病案首页自动汇总预览（禁止手工算费）">
                          <Descriptions.Item label="住院总费用">
                            ¥{Number((autoFillData.feeSummary as Record<string, number>).totalFee).toFixed(2)}
                          </Descriptions.Item>
                          <Descriptions.Item label="检验诊断费">
                            ¥{Number((autoFillData.feeSummary as Record<string, number>).labDiag).toFixed(2)}
                          </Descriptions.Item>
                          <Descriptions.Item label="床位费">
                            ¥{Number((autoFillData.feeSummary as Record<string, number>).bed).toFixed(2)}
                          </Descriptions.Item>
                          <Descriptions.Item label="HBsAg">
                            {String((autoFillData.infectiousFlags as Record<string, string>).hbsAg)}
                          </Descriptions.Item>
                          <Descriptions.Item label="HCV-Ab">
                            {String((autoFillData.infectiousFlags as Record<string, string>).hcvAb)}
                          </Descriptions.Item>
                          <Descriptions.Item label="HIV-Ab">
                            {String((autoFillData.infectiousFlags as Record<string, string>).hivAb)}
                          </Descriptions.Item>
                        </Descriptions>
                      </Card>
                    )}

                    <Form form={docForm} layout="vertical">
                      <Row gutter={8}>
                        <Col span={12}>
                          <Form.Item label="主诉 / 病例特点" name="chiefComplaint">
                            <Input placeholder="如：反复上腹胀痛 2 周" />
                          </Form.Item>
                        </Col>
                        <Col span={12}>
                          <Form.Item label="中医辨病辨证依据 / 中医诊断" name="tcmDiagBasis">
                            <Input placeholder="如：胃脘痛（脾胃虚弱证）" />
                          </Form.Item>
                        </Col>
                      </Row>
                      <Row gutter={8}>
                        <Col span={12}>
                          <Form.Item label="西医诊断依据 / 出院诊断" name="westDiagBasis">
                            <Input placeholder="如：慢性萎缩性胃炎；胃息肉" />
                          </Form.Item>
                        </Col>
                        <Col span={12}>
                          <Form.Item label="诊疗经过 / 沟通内容 / 出院医嘱" name="treatmentPlan">
                            <Input.TextArea rows={3} />
                          </Form.Item>
                        </Col>
                      </Row>
                      <Space>
                        <Button icon={<SaveOutlined />} disabled={activeDoc?.status === 'SIGNED'} onClick={() => void handleSaveDoc(false)}>
                          暂存草稿
                        </Button>
                        <Button type="primary" disabled={activeDoc?.status === 'SIGNED'} onClick={() => void handleSaveDoc(true)}>
                          {activeDoc?.status === 'SIGNED' ? '已签名锁定' : '医生签名锁定'}
                        </Button>
                        <Button
                          icon={<PrinterOutlined />}
                          onClick={() => {
                            if (!selectedAdm) return;
                            const title = DOC_TYPES.find((t) => t.value === docType)?.label ?? docType;
                            printEmrDocument({
                              title,
                              patientName: selectedAdm.patientName,
                              mrn: selectedAdm.mrn,
                              visitNo: selectedAdm.admNo,
                              status: activeDoc?.status ?? 'DRAFT',
                              content: docForm.getFieldsValue(),
                            });
                          }}
                        >
                          打印文书
                        </Button>
                      </Space>
                    </Form>
                  </Space>
                </Col>
              </Row>
            ),
          },
          {
            key: 'vitals',
            label: (
              <span>
                <LineChartOutlined /> 独立体温单 / 三测单 ({vitals.length})
              </span>
            ),
            children: (
              <Space direction="vertical" size={12} style={{ width: '100%' }}>
                {renderVitalsSvg()}
                <Form
                  form={vitalForm}
                  layout="inline"
                  initialValues={{ timeSlot: '10:00', hospDay: 1, temperature: 36.8, pulse: 76, respiration: 18, bpSystolic: 122, bpDiastolic: 78 }}
                  onFinish={handleSaveVital}
                >
                  <Form.Item label="时段" name="timeSlot">
                    <Select style={{ width: 90 }} options={['10:00', '14:00', '18:00', '22:00', 'DAILY'].map((s) => ({ value: s, label: s }))} />
                  </Form.Item>
                  <Form.Item label="住院日" name="hospDay"><InputNumber min={1} style={{ width: 65 }} /></Form.Item>
                  <Form.Item label="体温℃" name="temperature"><InputNumber min={34} max={42} step={0.1} style={{ width: 75 }} /></Form.Item>
                  <Form.Item label="脉搏" name="pulse"><InputNumber min={30} max={200} style={{ width: 70 }} /></Form.Item>
                  <Form.Item label="呼吸" name="respiration"><InputNumber min={8} max={60} style={{ width: 65 }} /></Form.Item>
                  <Form.Item label="收缩压" name="bpSystolic"><InputNumber min={50} max={250} style={{ width: 70 }} /></Form.Item>
                  <Form.Item label="舒张压" name="bpDiastolic"><InputNumber min={30} max={150} style={{ width: 70 }} /></Form.Item>
                  <Button type="primary" htmlType="submit">保存体温单</Button>
                </Form>
                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={vitals}
                  columns={[
                    { title: '日期', dataIndex: 'recordDate', width: 110, render: (v: string) => v?.slice(0, 10) },
                    { title: '时段', dataIndex: 'timeSlot', width: 80 },
                    { title: '住院日', dataIndex: 'hospDay', width: 70 },
                    { title: '体温℃', dataIndex: 'temperature', width: 80, render: (v: number | null) => (v && v >= 37.3 ? <Text type="danger" strong>{v}</Text> : v ?? '-') },
                    { title: '脉搏', dataIndex: 'pulse', width: 70 },
                    { title: '呼吸', dataIndex: 'respiration', width: 70 },
                    { title: '血压(mmHg)', render: (_, r) => (r.bpSystolic ? `${r.bpSystolic}/${r.bpDiastolic}` : '-'), width: 110 },
                    { title: '记录护士', dataIndex: 'recordedByName', width: 90 },
                  ]}
                />
              </Space>
            ),
          },
        ]}
      />
    </Card>
  );
}
