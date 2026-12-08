import { useEffect, useState } from 'react';
import {
  Alert,
  Button,
  Card,
  Col,
  Divider,
  Form,
  Input,
  InputNumber,
  List,
  Modal,
  Row,
  Select,
  Space,
  Table,
  Tabs,
  Tag,
  Typography,
  message,
} from 'antd';
import { CheckOutlined, FileTextOutlined, PlusOutlined, PrinterOutlined, ReloadOutlined, SaveOutlined, ThunderboltOutlined } from '@ant-design/icons';
import { apiFetch, DepartmentItem, WardItem } from '../api/client';
import { printAdmissionNotice, printEmrDocument, printPrescription } from '../utils/clinicalPrint';

const { Text } = Typography;

interface WaitlistItem {
  id: number;
  regNo: string;
  patientId: number;
  mrn: string;
  patientName: string;
  gender: string;
  deptName: string;
  feeType: string;
  regStatus: string;
  consultStatus: string;
  rowVersion: number;
  encounterId: number | null;
  primaryDiagName: string | null;
}

interface WorkbenchContext {
  registrationId: number;
  regNo: string;
  regRowVersion: number;
  consultStatus: string;
  encounter: {
    id: number;
    patientId: number;
    chiefComplaint: string | null;
    presentIllness: string | null;
    physicalExam: string | null;
    primaryDiagCode: string | null;
    primaryDiagName: string | null;
    rowVersion: number;
  };
  prescriptions: Array<{
    id: number;
    rxNo: string;
    rxType: string;
    status: string;
    totalAmount: number;
    createdAt: string;
  }>;
  admissionNotices: Array<{
    id: number;
    noticeNo: string;
    status: string;
    admitDiagName: string;
    targetDeptName: string;
    targetWardName: string;
    prepaySuggest: number;
  }>;
}

interface EmrDoc {
  id: number;
  status: string;
  currentVersion: number;
  rowVersion: number;
  contentJson: Record<string, string>;
}

interface DictOption {
  value: number;
  label: string;
  price: number;
  unit: string;
}

interface DraftRxItem {
  key: string;
  itemType: 'DRUG' | 'CHARGE_ITEM';
  itemId: number;
  itemName: string;
  unit: string;
  unitPrice: number;
  quantity: number;
  dosage?: string;
  frequency?: string;
}

export default function OutpatientWorkbenchView({
  departments,
  wards,
}: {
  departments: DepartmentItem[];
  wards: WardItem[];
}) {
  const [waitlist, setWaitlist] = useState<WaitlistItem[]>([]);
  const [scope, setScope] = useState('DEPT');
  const [selectedReg, setSelectedReg] = useState<WaitlistItem | null>(null);
  const [ctx, setCtx] = useState<WorkbenchContext | null>(null);
  const [opNote, setOpNote] = useState<EmrDoc | null>(null);
  const [isDirty, setIsDirty] = useState(false);

  const [noteForm] = Form.useForm();
  const [noticeForm] = Form.useForm();

  // 处方开立状态
  const [rxType, setRxType] = useState<'WESTERN' | 'HERBAL' | 'LAB' | 'EXAM' | 'TREATMENT'>('WESTERN');
  const [herbalDoses, setHerbalDoses] = useState(7);
  const [decoctionMethod, setDecoctionMethod] = useState('HOSPITAL_DECOCT');
  const [searchOpts, setSearchOpts] = useState<DictOption[]>([]);
  const [draftItems, setDraftItems] = useState<DraftRxItem[]>([]);
  const [templates, setTemplates] = useState<Array<{ id: number; name: string; items: Array<Record<string, unknown>> }>>([]);

  const loadWaitlist = async () => {
    const res = await apiFetch<{ scope: string; items: WaitlistItem[] }>('/api/v1/outpatient/waitlist');
    setScope(res.scope);
    setWaitlist(res.items.filter((x) => x.regStatus === 'REGISTERED'));
  };

  useEffect(() => {
    void loadWaitlist();
    void apiFetch<Array<{ id: number; name: string; items: Array<Record<string, unknown>> }>>('/api/v1/dict/order-templates')
      .then(setTemplates)
      .catch(() => {});
  }, []);

  // 安全临床快捷键（避让 F5/Ctrl+W/Ctrl+P）：F4 暂存病历草稿，F8 提交处方
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'F4' && ctx) {
        e.preventDefault();
        void handleSaveOpNote(false);
      } else if (e.key === 'F8' && ctx && draftItems.length > 0) {
        e.preventDefault();
        void handleSubmitRx();
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  });

  const applySpecialtyTemplate = async (tpl: { id: number; name: string; items: Array<Record<string, unknown>> }) => {
    if (!tpl.items || tpl.items.length === 0) return;
    const firstType = String(tpl.items[0].itemType || 'WESTERN').toUpperCase();
    if (firstType === 'HERBAL') {
      setRxType('HERBAL');
      setHerbalDoses(Number(tpl.items[0].herbalDoses) || 7);
      setDecoctionMethod(String(tpl.items[0].decoctionMethod || 'HOSPITAL_DECOCT'));
    } else if (firstType === 'LAB' || firstType === 'EXAM' || firstType === 'TREATMENT') {
      setRxType(firstType);
    } else {
      setRxType('WESTERN');
    }

    const matched: DraftRxItem[] = [];
    for (const raw of tpl.items) {
      const name = String(raw.itemName || '');
      const t = String(raw.itemType || 'DRUG').toUpperCase();
      const isDrug = t === 'DRUG' || t === 'HERBAL';
      const keyword = name.replace(/（.*）|\(.*\)/g, '').slice(0, 4);
      try {
        if (isDrug) {
          const res = await apiFetch<{ items: Array<{ id: number; name: string; baseUnit: string; retailPrice: number }> }>(
            `/api/v1/dict/drugs?q=${encodeURIComponent(keyword)}&pageSize=1`,
          );
          if (res.items[0]) {
            const d = res.items[0];
            matched.push({
              key: crypto.randomUUID(),
              itemType: 'DRUG',
              itemId: d.id,
              itemName: d.name,
              unit: d.baseUnit,
              unitPrice: Number(d.retailPrice),
              quantity: Number(raw.singleDoseQty || raw.quantity || 1),
              frequency: String(raw.frequency || 'QD'),
            });
          }
        } else {
          const res = await apiFetch<{ items: Array<{ id: number; name: string; unit: string; unitPrice: number }> }>(
            `/api/v1/dict/charge-items?q=${encodeURIComponent(keyword)}&pageSize=1`,
          );
          if (res.items[0]) {
            const c = res.items[0];
            matched.push({
              key: crypto.randomUUID(),
              itemType: 'CHARGE_ITEM',
              itemId: c.id,
              itemName: c.name,
              unit: c.unit,
              unitPrice: Number(c.unitPrice),
              quantity: Number(raw.quantity || 1),
              frequency: String(raw.frequency || 'STAT'),
            });
          }
        }
      } catch {
        // skip unresolved template item
      }
    }

    if (matched.length === 0) {
      message.warning(`组套【${tpl.name}】未在当前字典匹配到启用项目，请手工检索添加`);
      return;
    }
    setDraftItems((prev) => [...prev, ...matched]);
    setIsDirty(true);
    message.success(`已一键引用组套【${tpl.name}】（匹配 ${matched.length}/${tpl.items.length} 项）`);
  };

  const openPatient = async (item: WaitlistItem) => {
    const doOpen = async () => {
      try {
        const wb = await apiFetch<WorkbenchContext>(`/api/v1/outpatient/registrations/${item.id}/start-consult`, {
          method: 'POST',
          body: JSON.stringify({ rowVersion: item.rowVersion }),
        });
        setSelectedReg(item);
        setCtx(wb);
        setDraftItems([]);
        setIsDirty(false);

        const docs = await apiFetch<EmrDoc[]>(`/api/v1/emr/documents?encounterId=${wb.encounter.id}&docType=OP_NOTE`);
        const latest = docs[0] ?? null;
        setOpNote(latest);
        noteForm.setFieldsValue({
          chiefComplaint: latest?.contentJson?.chiefComplaint ?? wb.encounter.chiefComplaint ?? '',
          presentIllness: latest?.contentJson?.presentIllness ?? wb.encounter.presentIllness ?? '',
          physicalExam: latest?.contentJson?.physicalExam ?? wb.encounter.physicalExam ?? '',
          tcmFourDiag: latest?.contentJson?.tcmFourDiag ?? '',
          primaryDiagCode: latest?.contentJson?.primaryDiagCode ?? wb.encounter.primaryDiagCode ?? '',
          primaryDiagName: latest?.contentJson?.primaryDiagName ?? wb.encounter.primaryDiagName ?? '',
          treatmentPlan: latest?.contentJson?.treatmentPlan ?? '',
        });
        await loadWaitlist();
      } catch (e) {
        message.error(e instanceof Error ? e.message : '接诊失败');
      }
    };

    // 第 8.5 节：左栏切患者脏状态防丢草稿拦截
    if (isDirty && selectedReg && selectedReg.id !== item.id) {
      Modal.confirm({
        title: '当前患者有未保存的病历或处方草稿',
        content: `切换到【${item.patientName}】将丢弃当前未保存的修改，是否确认切换？`,
        okText: '放弃草稿并切换',
        cancelText: '留在当前患者',
        onOk: () => void doOpen(),
      });
    } else {
      await doOpen();
    }
  };

  const handleSaveOpNote = async (signAfter = false) => {
    if (!ctx) return;
    const values = noteForm.getFieldsValue();
    try {
      let docId = opNote?.id;
      let rowVer = opNote?.rowVersion ?? 1;

      if (!docId) {
        const created = await apiFetch<{ documentId: number; rowVersion: number }>('/api/v1/emr/documents', {
          method: 'POST',
          body: JSON.stringify({
            scene: 'OUTPATIENT',
            patientId: ctx.encounter.patientId,
            encounterId: ctx.encounter.id,
            docType: 'OP_NOTE',
            title: '门诊病历',
            contentJson: values,
          }),
        });
        docId = created.documentId;
        rowVer = created.rowVersion;
      } else {
        const updated = await apiFetch<{ documentId: number; rowVersion: number }>(`/api/v1/emr/documents/${docId}`, {
          method: 'PUT',
          body: JSON.stringify({ contentJson: values, rowVersion: rowVer }),
        });
        rowVer = updated.rowVersion;
      }

      if (signAfter && docId) {
        await apiFetch(`/api/v1/emr/documents/${docId}/sign`, {
          method: 'POST',
          body: JSON.stringify({
            rowVersion: rowVer,
            contentHtml: `<h3>门诊病历</h3><p>主诉：${values.chiefComplaint || ''}</p><p>诊断：${values.primaryDiagName || ''}</p>`,
          }),
        });
        message.success('门诊病历已签名锁定并同步接诊摘要');
      } else {
        message.success('门诊病历草稿已保存并同步接诊摘要');
      }

      const docs = await apiFetch<EmrDoc[]>(`/api/v1/emr/documents?encounterId=${ctx.encounter.id}&docType=OP_NOTE`);
      setOpNote(docs[0] ?? null);
      setIsDirty(false);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '保存病历失败');
    }
  };

  const searchCatalog = async (q: string) => {
    if (!q.trim()) return;
    if (rxType === 'WESTERN' || rxType === 'HERBAL') {
      const cat = rxType === 'HERBAL' ? '&category=HERBAL' : '';
      const res = await apiFetch<{ items: Array<{ id: number; drugCode: string; name: string; spec: string | null; baseUnit: string; retailPrice: number }> }>(
        `/api/v1/dict/drugs?q=${encodeURIComponent(q)}&pageSize=15${cat}`,
      );
      setSearchOpts(
        res.items.map((d) => ({
          value: d.id,
          label: `${d.name} ${d.spec || ''} (¥${Number(d.retailPrice).toFixed(2)}/${d.baseUnit})`,
          price: Number(d.retailPrice),
          unit: d.baseUnit,
        })),
      );
    } else {
      const res = await apiFetch<{ items: Array<{ id: number; itemCode: string; name: string; unit: string; unitPrice: number }> }>(
        `/api/v1/dict/charge-items?q=${encodeURIComponent(q)}&pageSize=15`,
      );
      setSearchOpts(
        res.items.map((c) => ({
          value: c.id,
          label: `${c.name} (¥${Number(c.unitPrice).toFixed(2)}/${c.unit})`,
          price: Number(c.unitPrice),
          unit: c.unit,
        })),
      );
    }
  };

  const addCatalogItem = (id: number) => {
    const opt = searchOpts.find((x) => x.value === id);
    if (!opt) return;
    setDraftItems((prev) => [
      ...prev,
      {
        key: crypto.randomUUID(),
        itemType: rxType === 'WESTERN' || rxType === 'HERBAL' ? 'DRUG' : 'CHARGE_ITEM',
        itemId: opt.value,
        itemName: opt.label,
        unit: opt.unit,
        unitPrice: opt.price,
        quantity: 1,
        frequency: rxType === 'WESTERN' ? 'TID' : 'STAT',
      },
    ]);
    setIsDirty(true);
  };

  const handleSubmitRx = async () => {
    if (!ctx || draftItems.length === 0) return;
    try {
      const res = await apiFetch<{ rxNo: string; totalAmount: number }>(
        `/api/v1/outpatient/encounters/${ctx.encounter.id}/prescriptions`,
        {
          method: 'POST',
          headers: { 'Idempotency-Key': crypto.randomUUID() },
          body: JSON.stringify({
            rxType,
            herbalDoses: rxType === 'HERBAL' ? herbalDoses : null,
            decoctionMethod: rxType === 'HERBAL' ? decoctionMethod : null,
            items: draftItems.map((d) => ({
              itemType: d.itemType,
              itemId: d.itemId,
              quantity: d.quantity,
              singleDoseQty: rxType === 'HERBAL' ? d.quantity : null,
              frequency: d.frequency,
              dosage: d.dosage,
            })),
          }),
        },
      );
      message.success(`处方已提交：${res.rxNo}（合计 ¥${Number(res.totalAmount).toFixed(2)}），可前往收费室结算`);
      setDraftItems([]);
      setIsDirty(false);
      if (selectedReg) {
        const refreshed = await apiFetch<WorkbenchContext>(`/api/v1/outpatient/registrations/${selectedReg.id}/start-consult`, {
          method: 'POST',
          body: JSON.stringify({ rowVersion: ctx.regRowVersion }),
        });
        setCtx(refreshed);
      }
    } catch (e) {
      message.error(e instanceof Error ? e.message : '处方提交失败');
    }
  };

  const handleIssueNotice = async (values: { targetDeptId: number; targetWardId: number; admitDiagName: string; prepaySuggest: number }) => {
    if (!ctx) return;
    try {
      const created = await apiFetch<{ noticeNo: string }>(
        `/api/v1/outpatient/encounters/${ctx.encounter.id}/admission-notices`,
        {
          method: 'POST',
          body: JSON.stringify(values),
        },
      );
      message.success(`入院通知单（住院证）已开立：${created.noticeNo}`);
      noticeForm.resetFields();
      if (selectedReg) {
        const refreshed = await apiFetch<WorkbenchContext>(`/api/v1/outpatient/registrations/${selectedReg.id}/start-consult`, {
          method: 'POST',
          body: JSON.stringify({ rowVersion: ctx.regRowVersion }),
        });
        setCtx(refreshed);
      }
    } catch (e) {
      message.error(e instanceof Error ? e.message : '开立住院证失败');
    }
  };

  const handleCompleteConsult = async () => {
    if (!ctx) return;
    await apiFetch(`/api/v1/outpatient/encounters/${ctx.encounter.id}/complete`, {
      method: 'POST',
      body: JSON.stringify({ rowVersion: ctx.encounter.rowVersion }),
    });
    message.success('已诊毕');
    await loadWaitlist();
  };

  return (
    <Row gutter={12}>
      <Col span={6}>
        <Card
          size="small"
          title={`待诊/就诊列表 (${scope === 'DEPT' ? '本科室共享' : '仅本人'})`}
          extra={<Button size="small" icon={<ReloadOutlined />} onClick={() => void loadWaitlist()} />}
        >
          <List
            size="small"
            dataSource={waitlist}
            renderItem={(item) => (
              <List.Item
                onClick={() => void openPatient(item)}
                style={{
                  cursor: 'pointer',
                  padding: '8px',
                  borderRadius: 4,
                  background: selectedReg?.id === item.id ? '#e6f4ff' : undefined,
                }}
              >
                <Space direction="vertical" size={2} style={{ width: '100%' }}>
                  <Space style={{ justifyContent: 'space-between', width: '100%' }}>
                    <Text strong>{item.patientName}</Text>
                    <Tag color={item.consultStatus === 'WAITING' ? 'orange' : item.consultStatus === 'IN_CONSULTATION' ? 'blue' : 'green'}>
                      {item.consultStatus === 'WAITING' ? '待接诊' : item.consultStatus === 'IN_CONSULTATION' ? '接诊中' : item.consultStatus === 'COMPLETED' ? '已完诊' : item.consultStatus}
                    </Tag>
                  </Space>
                  <Text type="secondary" style={{ fontSize: 12 }}>
                    {item.deptName} · {item.feeType === 'YB_LOCAL' ? '本地医保' : item.feeType === 'YB_REMOTE' ? '异地医保' : '自费'}
                  </Text>
                </Space>
              </List.Item>
            )}
          />
        </Card>
      </Col>

      <Col span={18}>
        {!ctx || !selectedReg ? (
          <Card size="small">
            <Alert type="info" showIcon message="请在左侧待诊列表中点击一名患者开始接诊（保持患者上下文，不跳页完成病历/处方/住院证）" />
          </Card>
        ) : (
          <Space direction="vertical" size={10} style={{ width: '100%' }}>
            <Card
              size="small"
              style={{ background: '#f0f7ff', borderColor: '#91caff' }}
              bodyStyle={{ padding: '8px 12px' }}
            >
              <Space style={{ justifyContent: 'space-between', width: '100%' }}>
                <Space size={16}>
                  <Text strong style={{ fontSize: 15 }}>{selectedReg.patientName}</Text>
                  <Tag>{selectedReg.mrn}</Tag>
                  <Text type="secondary">门诊号：{ctx.regNo}</Text>
                  <Tag color="blue">{selectedReg.deptName}</Tag>
                  {isDirty && <Tag color="red">有未保存草稿</Tag>}
                </Space>
                <Button size="small" type="primary" icon={<CheckOutlined />} onClick={() => void handleCompleteConsult()}>
                  诊毕
                </Button>
              </Space>
            </Card>

            <Card size="small">
              <Tabs
                items={[
                  {
                    key: 'op-note',
                    label: (
                      <span>
                        <FileTextOutlined /> 门诊病历 (OP_NOTE)
                      </span>
                    ),
                    children: (
                      <Form
                        form={noteForm}
                        layout="vertical"
                        onValuesChange={() => setIsDirty(true)}
                      >
                        <Row gutter={8}>
                          <Col span={12}>
                            <Form.Item label="主诉" name="chiefComplaint">
                              <Input placeholder="如：反复上腹胀痛 2 周" />
                            </Form.Item>
                          </Col>
                          <Col span={8}>
                            <Form.Item label="初步诊断" name="primaryDiagName">
                              <Input placeholder="如：慢性胃炎 / 脾胃虚弱证" />
                            </Form.Item>
                          </Col>
                          <Col span={4}>
                            <Form.Item label="诊断码" name="primaryDiagCode">
                              <Input placeholder="K29.5" />
                            </Form.Item>
                          </Col>
                        </Row>
                        <Row gutter={8}>
                          <Col span={12}>
                            <Form.Item label="现病史" name="presentIllness">
                              <Input.TextArea rows={2} />
                            </Form.Item>
                          </Col>
                          <Col span={12}>
                            <Form.Item label="体格检查 / 中医四诊" name="tcmFourDiag">
                              <Input.TextArea rows={2} placeholder="舌淡苔白腻，脉弦细..." />
                            </Form.Item>
                          </Col>
                        </Row>
                        <Form.Item label="处理与医嘱建议" name="treatmentPlan">
                          <Input.TextArea rows={2} />
                        </Form.Item>
                        <Space>
                          <Button
                            icon={<SaveOutlined />}
                            disabled={opNote?.status === 'SIGNED'}
                            onClick={() => void handleSaveOpNote(false)}
                          >
                            暂存草稿 (F4)
                          </Button>
                          <Button
                            type="primary"
                            disabled={opNote?.status === 'SIGNED'}
                            onClick={() => void handleSaveOpNote(true)}
                          >
                            {opNote?.status === 'SIGNED' ? '已签名锁定' : '医生签名锁定'}
                          </Button>
                          <Button
                            icon={<PrinterOutlined />}
                            onClick={() =>
                              printEmrDocument({
                                title: '门诊病历',
                                patientName: selectedReg.patientName,
                                mrn: selectedReg.mrn,
                                visitNo: ctx.regNo,
                                status: opNote?.status ?? 'DRAFT',
                                content: noteForm.getFieldsValue(),
                              })
                            }
                          >
                            打印门诊病历
                          </Button>
                        </Space>
                      </Form>
                    ),
                  },
                  {
                    key: 'rx',
                    label: `处方与检查申请 (${ctx.prescriptions.length})`,
                    children: (
                      <Space direction="vertical" size={10} style={{ width: '100%' }}>
                        {templates.length > 0 && (
                          <Space wrap size={6}>
                            <Text type="secondary">
                              <ThunderboltOutlined /> 专科组套一键开单：
                            </Text>
                            {templates.map((t) => (
                              <Button key={t.id} size="small" type="dashed" onClick={() => void applySpecialtyTemplate(t)}>
                                {t.name}
                              </Button>
                            ))}
                          </Space>
                        )}
                        <Space wrap>
                          <Select
                            value={rxType}
                            style={{ width: 130 }}
                            onChange={(v) => { setRxType(v); setSearchOpts([]); }}
                            options={[
                              { value: 'WESTERN', label: '西药/中成药' },
                              { value: 'HERBAL', label: '中药饮片' },
                              { value: 'LAB', label: '检验申请' },
                              { value: 'EXAM', label: '检查申请' },
                              { value: 'TREATMENT', label: '中医/治疗处置' },
                            ]}
                          />
                          {rxType === 'HERBAL' && (
                            <>
                              <InputNumber min={1} max={30} value={herbalDoses} onChange={(v) => setHerbalDoses(v ?? 7)} addonBefore="付数" style={{ width: 110 }} />
                              <Select
                                value={decoctionMethod}
                                onChange={setDecoctionMethod}
                                style={{ width: 110 }}
                                options={[
                                  { value: 'HOSPITAL_DECOCT', label: '代煎' },
                                  { value: 'SELF_DECOCT', label: '自煎' },
                                ]}
                              />
                            </>
                          )}
                          <Select
                            showSearch
                            filterOption={false}
                            style={{ width: 360 }}
                            placeholder="输入拼音码/名称检索并回车加入处方"
                            onSearch={(v) => void searchCatalog(v)}
                            onSelect={(v) => addCatalogItem(v as number)}
                            options={searchOpts}
                          />
                        </Space>

                        <Table
                          size="small"
                          rowKey="key"
                          pagination={false}
                          dataSource={draftItems}
                          columns={[
                            { title: '项目', dataIndex: 'itemName' },
                            {
                              title: rxType === 'HERBAL' ? '单剂克数' : '数量',
                              width: 100,
                              render: (_, r) => (
                                <InputNumber
                                  size="small"
                                  min={1}
                                  value={r.quantity}
                                  onChange={(v) =>
                                    setDraftItems((prev) =>
                                      prev.map((x) => (x.key === r.key ? { ...x, quantity: v ?? 1 } : x)),
                                    )
                                  }
                                />
                              ),
                            },
                            { title: '频次', dataIndex: 'frequency', width: 80 },
                            {
                              title: '小计',
                              width: 90,
                              render: (_, r) => {
                                const mult = rxType === 'HERBAL' ? herbalDoses : 1;
                                return `¥${(r.quantity * mult * r.unitPrice).toFixed(2)}`;
                              },
                            },
                            {
                              title: '移除',
                              width: 65,
                              render: (_, r) => (
                                <Button size="small" danger type="link" onClick={() => setDraftItems((p) => p.filter((x) => x.key !== r.key))}>
                                  删
                                </Button>
                              ),
                            },
                          ]}
                        />

                        <Button type="primary" icon={<PlusOutlined />} disabled={draftItems.length === 0} onClick={() => void handleSubmitRx()}>
                          提交处方并生成待收费明细 (F8)
                        </Button>

                        <Divider style={{ margin: '8px 0' }} />
                        <Table
                          size="small"
                          rowKey="id"
                          pagination={false}
                          dataSource={ctx.prescriptions}
                          columns={[
                            { title: '处方号', dataIndex: 'rxNo', width: 170 },
                            { title: '类型', dataIndex: 'rxType', width: 100 },
                            { title: '状态', dataIndex: 'status', width: 100, render: (v: string) => <Tag color="blue">{v}</Tag> },
                            { title: '金额', dataIndex: 'totalAmount', width: 100, render: (v: number) => `¥${Number(v).toFixed(2)}` },
                            {
                              title: '打印',
                              width: 95,
                              render: (_, r) => (
                                <Button
                                  size="small"
                                  icon={<PrinterOutlined />}
                                  onClick={() =>
                                    printPrescription({
                                      rxNo: r.rxNo,
                                      rxType: r.rxType,
                                      patientName: selectedReg.patientName,
                                      mrn: selectedReg.mrn,
                                      deptName: selectedReg.deptName,
                                      regNo: ctx.regNo,
                                      diagName: noteForm.getFieldValue('primaryDiagName'),
                                      totalAmount: r.totalAmount,
                                      createdAt: r.createdAt,
                                    })
                                  }
                                >
                                  处方笺
                                </Button>
                              ),
                            },
                          ]}
                        />
                      </Space>
                    ),
                  },
                  {
                    key: 'notice',
                    label: `入院通知单/住院证 (${ctx.admissionNotices.length})`,
                    children: (
                      <Space direction="vertical" size={10} style={{ width: '100%' }}>
                        <Form
                          form={noticeForm}
                          layout="inline"
                          initialValues={{
                            targetDeptId: departments.find((d) => d.name.includes('消化'))?.id ?? departments[0]?.id,
                            targetWardId: wards[0]?.id,
                            prepaySuggest: 2000,
                          }}
                          onFinish={handleIssueNotice}
                        >
                          <Form.Item label="拟入院科室" name="targetDeptId" rules={[{ required: true }]}>
                            <Select style={{ width: 140 }} options={departments.map((d) => ({ value: d.id, label: d.name }))} />
                          </Form.Item>
                          <Form.Item label="拟入病区" name="targetWardId" rules={[{ required: true }]}>
                            <Select style={{ width: 140 }} options={wards.map((w) => ({ value: w.id, label: w.name }))} />
                          </Form.Item>
                          <Form.Item label="入院诊断" name="admitDiagName" rules={[{ required: true }]}>
                            <Input style={{ width: 200 }} placeholder="如：胃息肉待查" />
                          </Form.Item>
                          <Form.Item label="建议预交金" name="prepaySuggest">
                            <InputNumber min={0} step={500} />
                          </Form.Item>
                          <Button type="primary" htmlType="submit">
                            开立住院证
                          </Button>
                        </Form>
                        <Table
                          size="small"
                          rowKey="id"
                          pagination={false}
                          dataSource={ctx.admissionNotices}
                          columns={[
                            { title: '住院证号', dataIndex: 'noticeNo', width: 170 },
                            { title: '目标科室', dataIndex: 'targetDeptName', width: 110 },
                            { title: '目标病区', dataIndex: 'targetWardName', width: 120 },
                            { title: '入院诊断', dataIndex: 'admitDiagName' },
                            { title: '建议预交金', dataIndex: 'prepaySuggest', width: 100, render: (v: number) => `¥${Number(v).toFixed(2)}` },
                            { title: '状态', dataIndex: 'status', width: 90, render: (v: string) => <Tag color="green">{v}</Tag> },
                            {
                              title: '打印',
                              width: 95,
                              render: (_, r) => (
                                <Button
                                  size="small"
                                  icon={<PrinterOutlined />}
                                  onClick={() =>
                                    printAdmissionNotice({
                                      noticeNo: r.noticeNo,
                                      patientName: selectedReg.patientName,
                                      mrn: selectedReg.mrn,
                                      targetDeptName: r.targetDeptName,
                                      targetWardName: r.targetWardName,
                                      admitDiagName: r.admitDiagName,
                                      prepaySuggest: r.prepaySuggest,
                                    })
                                  }
                                >
                                  住院证
                                </Button>
                              ),
                            },
                          ]}
                        />
                      </Space>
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
