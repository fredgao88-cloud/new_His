import { useEffect, useState } from 'react';
import {
  Button,
  Card,
  Col,
  Form,
  Input,
  Modal,
  Row,
  Select,
  Space,
  Switch,
  Table,
  Tag,
  message,
} from 'antd';
import { PlusOutlined, ReloadOutlined } from '@ant-design/icons';
import { apiFetch } from '../api/client';

interface DeptRow {
  id: number;
  code: string;
  name: string;
  deptType: string;
  pinyinCode: string | null;
  isActive: boolean;
}

interface WardRow {
  id: number;
  code: string;
  name: string;
  deptId: number | null;
  deptName: string | null;
  totalBeds: number;
  vacantBeds: number;
}

interface StaffRow {
  id: number;
  staffNo: string;
  name: string;
  staffType: string;
  title: string | null;
  deptId: number | null;
  deptName: string | null;
  wardId: number | null;
  wardName: string | null;
  ybPractitionerCode: string | null;
  isActive: boolean;
}

export default function OrgMaintenanceTab() {
  const [depts, setDepts] = useState<DeptRow[]>([]);
  const [wards, setWards] = useState<WardRow[]>([]);
  const [staff, setStaff] = useState<StaffRow[]>([]);

  const [deptModalOpen, setDeptModalOpen] = useState(false);
  const [editingDept, setEditingDept] = useState<DeptRow | null>(null);
  const [deptForm] = Form.useForm();

  const [wardModalOpen, setWardModalOpen] = useState(false);
  const [wardForm] = Form.useForm();

  const [bedModalWard, setBedModalWard] = useState<WardRow | null>(null);
  const [bedNo, setBedNo] = useState('');

  const [staffModalOpen, setStaffModalOpen] = useState(false);
  const [editingStaff, setEditingStaff] = useState<StaffRow | null>(null);
  const [staffForm] = Form.useForm();

  const loadAll = async () => {
    const [d, w, s] = await Promise.all([
      apiFetch<DeptRow[]>('/api/v1/sys/departments/all'),
      apiFetch<WardRow[]>('/api/v1/sys/wards'),
      apiFetch<StaffRow[]>('/api/v1/sys/staff'),
    ]);
    setDepts(d);
    setWards(w);
    setStaff(s);
  };

  useEffect(() => {
    void loadAll();
  }, []);

  const openCreateDept = () => {
    setEditingDept(null);
    deptForm.resetFields();
    deptForm.setFieldsValue({ deptType: 'BOTH', isActive: true });
    setDeptModalOpen(true);
  };

  const openEditDept = (row: DeptRow) => {
    setEditingDept(row);
    deptForm.setFieldsValue(row);
    setDeptModalOpen(true);
  };

  const handleSaveDept = async (values: Record<string, unknown>) => {
    try {
      if (editingDept) {
        await apiFetch(`/api/v1/sys/departments/${editingDept.id}`, {
          method: 'PUT',
          body: JSON.stringify({ ...values, code: editingDept.code }),
        });
        message.success(`科室 ${values.name} 已更新`);
      } else {
        await apiFetch('/api/v1/sys/departments', {
          method: 'POST',
          body: JSON.stringify(values),
        });
        message.success(`科室 ${values.name} 已新建`);
      }
      setDeptModalOpen(false);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '保存科室失败');
    }
  };

  const handleSaveWard = async (values: Record<string, unknown>) => {
    try {
      await apiFetch('/api/v1/sys/wards', {
        method: 'POST',
        body: JSON.stringify({ ...values, isActive: true }),
      });
      message.success(`病区 ${values.name} 已新建`);
      setWardModalOpen(false);
      wardForm.resetFields();
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '新建病区失败');
    }
  };

  const handleAddBed = async () => {
    if (!bedModalWard || !bedNo.trim()) return;
    try {
      await apiFetch('/api/v1/sys/beds', {
        method: 'POST',
        body: JSON.stringify({ wardId: bedModalWard.id, bedNo: bedNo.trim() }),
      });
      message.success(`已为 ${bedModalWard.name} 新增床位 ${bedNo.trim()}`);
      setBedModalWard(null);
      setBedNo('');
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '新增床位失败');
    }
  };

  const openCreateStaff = () => {
    setEditingStaff(null);
    staffForm.resetFields();
    staffForm.setFieldsValue({ staffType: 'DOCTOR', isActive: true });
    setStaffModalOpen(true);
  };

  const openEditStaff = (row: StaffRow) => {
    setEditingStaff(row);
    staffForm.setFieldsValue(row);
    setStaffModalOpen(true);
  };

  const handleSaveStaff = async (values: Record<string, unknown>) => {
    try {
      if (editingStaff) {
        await apiFetch(`/api/v1/sys/staff/${editingStaff.id}`, {
          method: 'PUT',
          body: JSON.stringify({ ...values, staffNo: editingStaff.staffNo }),
        });
        message.success(`员工 ${values.name} 已更新`);
      } else {
        await apiFetch('/api/v1/sys/staff', {
          method: 'POST',
          body: JSON.stringify(values),
        });
        message.success(`员工 ${values.name} 已新建`);
      }
      setStaffModalOpen(false);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '保存员工失败');
    }
  };

  return (
    <Space direction="vertical" size={14} style={{ width: '100%' }}>
      <Row gutter={12}>
        <Col span={14}>
          <Card
            size="small"
            title={`科室维护（${depts.length}）`}
            extra={
              <Space>
                <Button size="small" icon={<ReloadOutlined />} onClick={() => void loadAll()} />
                <Button size="small" type="primary" icon={<PlusOutlined />} onClick={openCreateDept}>
                  新建科室
                </Button>
              </Space>
            }
          >
            <Table
              size="small"
              rowKey="id"
              pagination={{ pageSize: 8, showSizeChanger: false }}
              dataSource={depts}
              columns={[
                { title: '编码', dataIndex: 'code', width: 75 },
                { title: '科室名称', dataIndex: 'name' },
                {
                  title: '类型',
                  dataIndex: 'deptType',
                  width: 105,
                  render: (v: string) => <Tag color={v === 'BOTH' ? 'blue' : v === 'TECH' ? 'cyan' : 'default'}>{v}</Tag>,
                },
                { title: '拼音码', dataIndex: 'pinyinCode', width: 80 },
                {
                  title: '状态',
                  dataIndex: 'isActive',
                  width: 75,
                  render: (v: boolean) => <Tag color={v ? 'green' : 'default'}>{v ? '启用' : '停用'}</Tag>,
                },
                {
                  title: '操作',
                  width: 75,
                  render: (_, r) => (
                    <Button size="small" type="link" onClick={() => openEditDept(r)}>
                      编辑
                    </Button>
                  ),
                },
              ]}
            />
          </Card>
        </Col>

        <Col span={10}>
          <Card
            size="small"
            title={`病区与床位维护（${wards.length}）`}
            extra={
              <Button size="small" type="primary" icon={<PlusOutlined />} onClick={() => setWardModalOpen(true)}>
                新建病区
              </Button>
            }
          >
            <Table
              size="small"
              rowKey="id"
              pagination={false}
              dataSource={wards}
              columns={[
                { title: '编码', dataIndex: 'code', width: 70 },
                { title: '病区名称', dataIndex: 'name' },
                { title: '归属科室', dataIndex: 'deptName', width: 105 },
                { title: '空床/总床', width: 90, render: (_, r) => `${r.vacantBeds}/${r.totalBeds}` },
                {
                  title: '操作',
                  width: 85,
                  render: (_, r) => (
                    <Button size="small" type="link" onClick={() => { setBedModalWard(r); setBedNo(''); }}>
                      加床位
                    </Button>
                  ),
                },
              ]}
            />
          </Card>
        </Col>
      </Row>

      <Card
        size="small"
        title={`医院员工档案维护（${staff.length}）`}
        extra={
          <Button size="small" type="primary" icon={<PlusOutlined />} onClick={openCreateStaff}>
            新建员工
          </Button>
        }
      >
        <Table
          size="small"
          rowKey="id"
          pagination={{ pageSize: 8, showSizeChanger: false }}
          dataSource={staff}
          columns={[
            { title: '工号', dataIndex: 'staffNo', width: 95 },
            { title: '姓名', dataIndex: 'name', width: 100 },
            { title: '岗位类型', dataIndex: 'staffType', width: 110, render: (v: string) => <Tag color="blue">{v}</Tag> },
            { title: '职称', dataIndex: 'title', width: 100 },
            { title: '所属科室', dataIndex: 'deptName', width: 120 },
            { title: '医保医师码', dataIndex: 'ybPractitionerCode', width: 140 },
            { title: '状态', dataIndex: 'isActive', width: 75, render: (v: boolean) => <Tag color={v ? 'green' : 'default'}>{v ? '在职' : '停用'}</Tag> },
            {
              title: '操作',
              width: 75,
              render: (_, r) => (
                <Button size="small" type="link" onClick={() => openEditStaff(r)}>
                  编辑
                </Button>
              ),
            },
          ]}
        />
      </Card>

      {/* 新建/编辑科室弹窗 */}
      <Modal
        open={deptModalOpen}
        title={editingDept ? `编辑科室：${editingDept.name}` : '新建科室'}
        onCancel={() => setDeptModalOpen(false)}
        onOk={() => deptForm.submit()}
      >
        <Form form={deptForm} layout="vertical" onFinish={handleSaveDept}>
          <Form.Item label="科室编码" name="code" rules={[{ required: true }]}>
            <Input disabled={Boolean(editingDept)} placeholder="如 03 / KS26" />
          </Form.Item>
          <Form.Item label="科室名称" name="name" rules={[{ required: true }]}>
            <Input placeholder="如 针灸推拿科" />
          </Form.Item>
          <Form.Item label="科室类型" name="deptType" rules={[{ required: true }]}>
            <Select
              options={[
                { value: 'BOTH', label: '门急诊+住院 (BOTH)' },
                { value: 'OUTPATIENT', label: '纯门诊 (OUTPATIENT)' },
                { value: 'INPATIENT', label: '纯住院 (INPATIENT)' },
                { value: 'TECH', label: '医技/药房 (TECH)' },
                { value: 'ADMIN', label: '行政/收费 (ADMIN)' },
              ]}
            />
          </Form.Item>
          <Form.Item label="拼音简码" name="pinyinCode">
            <Input placeholder="如 ZJTNK" />
          </Form.Item>
          <Form.Item label="是否启用" name="isActive" valuePropName="checked">
            <Switch />
          </Form.Item>
        </Form>
      </Modal>

      {/* 新建病区弹窗 */}
      <Modal
        open={wardModalOpen}
        title="新建病区"
        onCancel={() => setWardModalOpen(false)}
        onOk={() => wardForm.submit()}
      >
        <Form form={wardForm} layout="vertical" onFinish={handleSaveWard}>
          <Form.Item label="病区编码" name="code" rules={[{ required: true }]}>
            <Input placeholder="如 W03" />
          </Form.Item>
          <Form.Item label="病区名称" name="name" rules={[{ required: true }]}>
            <Input placeholder="如 康复三病区" />
          </Form.Item>
          <Form.Item label="归属科室" name="deptId">
            <Select allowClear options={depts.filter((d) => d.isActive).map((d) => ({ value: d.id, label: d.name }))} />
          </Form.Item>
        </Form>
      </Modal>

      {/* 新增床位弹窗 */}
      <Modal
        open={Boolean(bedModalWard)}
        title={`为【${bedModalWard?.name ?? ''}】新增床位`}
        onCancel={() => setBedModalWard(null)}
        onOk={handleAddBed}
      >
        <Input value={bedNo} onChange={(e) => setBedNo(e.target.value)} placeholder="如 11床 / 加1床" />
      </Modal>

      {/* 新建/编辑员工弹窗 */}
      <Modal
        open={staffModalOpen}
        title={editingStaff ? `编辑员工：${editingStaff.name}` : '新建医院员工'}
        onCancel={() => setStaffModalOpen(false)}
        onOk={() => staffForm.submit()}
      >
        <Form form={staffForm} layout="vertical" onFinish={handleSaveStaff}>
          <Form.Item label="员工工号" name="staffNo" rules={[{ required: true }]}>
            <Input disabled={Boolean(editingStaff)} placeholder="如 1008" />
          </Form.Item>
          <Form.Item label="姓名" name="name" rules={[{ required: true }]}>
            <Input />
          </Form.Item>
          <Form.Item label="岗位类型" name="staffType" rules={[{ required: true }]}>
            <Select
              options={[
                { value: 'DOCTOR', label: '医生 (DOCTOR)' },
                { value: 'NURSE', label: '护士 (NURSE)' },
                { value: 'PHARMACIST', label: '药师 (PHARMACIST)' },
                { value: 'CASHIER', label: '收费员 (CASHIER)' },
                { value: 'ADMIN', label: '管理员 (ADMIN)' },
              ]}
            />
          </Form.Item>
          <Form.Item label="职称" name="title">
            <Input placeholder="如 主治医师 / 主管护师" />
          </Form.Item>
          <Form.Item label="所属科室" name="deptId">
            <Select allowClear options={depts.filter((d) => d.isActive).map((d) => ({ value: d.id, label: d.name }))} />
          </Form.Item>
          <Form.Item label="医保医师/药师贯标码" name="ybPractitionerCode">
            <Input placeholder="国家医保贯标编码（可选）" />
          </Form.Item>
          <Form.Item label="在职启用" name="isActive" valuePropName="checked">
            <Switch />
          </Form.Item>
        </Form>
      </Modal>
    </Space>
  );
}
