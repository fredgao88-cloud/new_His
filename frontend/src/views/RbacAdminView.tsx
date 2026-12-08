import { useEffect, useState } from 'react';
import {
  Button,
  Card,
  Checkbox,
  Divider,
  Form,
  Input,
  Modal,
  Select,
  Space,
  Switch,
  Table,
  Tabs,
  Tag,
  Typography,
  message,
} from 'antd';
import {
  AuditOutlined,
  KeyOutlined,
  PlusOutlined,
  ReloadOutlined,
  SafetyOutlined,
  UserOutlined,
} from '@ant-design/icons';
import { apiFetch } from '../api/client';

const { Text } = Typography;

interface PermissionMeta {
  code: string;
  name: string;
  group: string;
}

interface RoleItem {
  id: number;
  code: string;
  name: string;
  permissions: string[];
  userCount: number;
}

interface UserItem {
  id: number;
  username: string;
  staffId: number | null;
  staffNo: string;
  displayName: string;
  staffType: string | null;
  deptName: string | null;
  isActive: boolean;
  isLocked: boolean;
  lastLoginAt: string | null;
  roleIds: number[];
  roles: Array<{ id: number; code: string; name: string }>;
}

interface StaffItem {
  id: number;
  staffNo: string;
  name: string;
  deptName: string | null;
}

interface AuditLogItem {
  id: number;
  traceId: string;
  actorName: string | null;
  action: string;
  resourceType: string;
  resourceId: string;
  afterJson: string | null;
  clientIp: string | null;
  createdAt: string;
}

export default function RbacAdminView() {
  const [permissions, setPermissions] = useState<PermissionMeta[]>([]);
  const [roles, setRoles] = useState<RoleItem[]>([]);
  const [users, setUsers] = useState<UserItem[]>([]);
  const [staffList, setStaffList] = useState<StaffItem[]>([]);
  const [auditLogs, setAuditLogs] = useState<AuditLogItem[]>([]);
  const [userQ, setUserQ] = useState('');

  // Modals
  const [userModalOpen, setUserModalOpen] = useState(false);
  const [editingUser, setEditingUser] = useState<UserItem | null>(null);
  const [userForm] = Form.useForm();

  const [resetUser, setResetUser] = useState<UserItem | null>(null);
  const [newPwd, setNewPwd] = useState('NewHis@2026');

  const [roleModalOpen, setRoleModalOpen] = useState(false);
  const [editingRole, setEditingRole] = useState<RoleItem | null>(null);
  const [roleForm] = Form.useForm();

  const loadAll = async (q = userQ) => {
    const [p, r, u, s, a] = await Promise.all([
      apiFetch<PermissionMeta[]>('/api/v1/rbac/permissions'),
      apiFetch<RoleItem[]>('/api/v1/rbac/roles'),
      apiFetch<UserItem[]>(`/api/v1/rbac/users${q ? `?q=${encodeURIComponent(q)}` : ''}`),
      apiFetch<StaffItem[]>('/api/v1/sys/staff'),
      apiFetch<AuditLogItem[]>('/api/v1/rbac/audit-logs'),
    ]);
    setPermissions(p);
    setRoles(r);
    setUsers(u);
    setStaffList(s);
    setAuditLogs(a);
  };

  useEffect(() => {
    void loadAll('');
  }, []);

  const openCreateUser = () => {
    setEditingUser(null);
    userForm.resetFields();
    userForm.setFieldsValue({ isActive: true, isLocked: false, roleIds: [] });
    setUserModalOpen(true);
  };

  const openEditUser = (u: UserItem) => {
    setEditingUser(u);
    userForm.setFieldsValue({
      username: u.username,
      staffId: u.staffId,
      isActive: u.isActive,
      isLocked: u.isLocked,
      roleIds: u.roleIds,
    });
    setUserModalOpen(true);
  };

  const handleSaveUser = async (values: Record<string, unknown>) => {
    try {
      if (editingUser) {
        await apiFetch(`/api/v1/rbac/users/${editingUser.id}`, {
          method: 'PUT',
          body: JSON.stringify({
            staffId: values.staffId ?? null,
            isActive: Boolean(values.isActive),
            isLocked: Boolean(values.isLocked),
            roleIds: values.roleIds ?? [],
          }),
        });
        message.success(`账号 ${editingUser.username} 已更新`);
      } else {
        await apiFetch('/api/v1/rbac/users', {
          method: 'POST',
          body: JSON.stringify({
            username: values.username,
            password: values.password,
            staffId: values.staffId ?? null,
            roleIds: values.roleIds ?? [],
          }),
        });
        message.success(`新账号 ${values.username} 创建成功`);
      }
      setUserModalOpen(false);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '保存用户失败');
    }
  };

  const handleResetPassword = async () => {
    if (!resetUser) return;
    try {
      await apiFetch(`/api/v1/rbac/users/${resetUser.id}/reset-password`, {
        method: 'POST',
        body: JSON.stringify({ newPassword: newPwd }),
      });
      message.success(`已重置 ${resetUser.username} 密码并解除锁定`);
      setResetUser(null);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '重置密码失败');
    }
  };

  const openCreateRole = () => {
    setEditingRole(null);
    roleForm.resetFields();
    roleForm.setFieldsValue({ permissions: [] });
    setRoleModalOpen(true);
  };

  const openEditRole = (r: RoleItem) => {
    setEditingRole(r);
    roleForm.setFieldsValue({ code: r.code, name: r.name, permissions: r.permissions });
    setRoleModalOpen(true);
  };

  const handleSaveRole = async (values: { code: string; name: string; permissions: string[] }) => {
    try {
      if (editingRole) {
        await apiFetch(`/api/v1/rbac/roles/${editingRole.id}`, {
          method: 'PUT',
          body: JSON.stringify({ code: editingRole.code, name: values.name, permissions: values.permissions ?? [] }),
        });
        message.success(`角色 ${values.name} 权限已更新`);
      } else {
        await apiFetch('/api/v1/rbac/roles', {
          method: 'POST',
          body: JSON.stringify({ code: values.code, name: values.name, permissions: values.permissions ?? [] }),
        });
        message.success(`角色 ${values.name} 已创建`);
      }
      setRoleModalOpen(false);
      await loadAll();
    } catch (e) {
      message.error(e instanceof Error ? e.message : '保存角色失败');
    }
  };

  const permGroups = Array.from(new Set(permissions.map((p) => p.group)));

  return (
    <Card
      size="small"
      title="RBAC 用户账号、角色权限矩阵与安全审计"
      extra={
        <Button size="small" icon={<ReloadOutlined />} onClick={() => void loadAll()}>
          刷新
        </Button>
      }
    >
      <Tabs
        items={[
          {
            key: 'users',
            label: (
              <span>
                <UserOutlined /> 用户账号管理 ({users.length})
              </span>
            ),
            children: (
              <Space direction="vertical" size={10} style={{ width: '100%' }}>
                <Space>
                  <Input
                    allowClear
                    style={{ width: 260 }}
                    placeholder="按账号 / 姓名 / 工号搜索"
                    value={userQ}
                    onChange={(e) => setUserQ(e.target.value)}
                    onPressEnter={() => void loadAll(userQ)}
                  />
                  <Button onClick={() => void loadAll(userQ)}>查询</Button>
                  <Button type="primary" icon={<PlusOutlined />} onClick={openCreateUser}>
                    新建用户账号
                  </Button>
                </Space>

                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={users}
                  columns={[
                    { title: '登录账号', dataIndex: 'username', width: 120, render: (v: string) => <Text strong>{v}</Text> },
                    { title: '绑定员工', render: (_, r) => `${r.displayName} (${r.staffNo || '-'})`, width: 170 },
                    { title: '所属科室', dataIndex: 'deptName', width: 120, render: (v: string | null) => v || '-' },
                    {
                      title: '已分配角色',
                      render: (_, r) => (
                        <Space wrap size={4}>
                          {r.roles.map((ro) => (
                            <Tag key={ro.id} color={ro.code === 'ROLE_ADMIN' ? 'purple' : 'blue'}>
                              {ro.name}
                            </Tag>
                          ))}
                        </Space>
                      ),
                    },
                    {
                      title: '状态',
                      width: 110,
                      render: (_, r) =>
                        r.isLocked ? (
                          <Tag color="red">已锁定</Tag>
                        ) : r.isActive ? (
                          <Tag color="green">正常</Tag>
                        ) : (
                          <Tag color="default">已停用</Tag>
                        ),
                    },
                    {
                      title: '操作',
                      width: 175,
                      render: (_, r) => (
                        <Space>
                          <Button size="small" onClick={() => openEditUser(r)}>
                            配置角色
                          </Button>
                          <Button size="small" icon={<KeyOutlined />} onClick={() => { setResetUser(r); setNewPwd('NewHis@2026'); }}>
                            重置密码
                          </Button>
                        </Space>
                      ),
                    },
                  ]}
                />
              </Space>
            ),
          },
          {
            key: 'roles',
            label: (
              <span>
                <SafetyOutlined /> 角色与权限矩阵 ({roles.length})
              </span>
            ),
            children: (
              <Space direction="vertical" size={10} style={{ width: '100%' }}>
                <Button type="primary" icon={<PlusOutlined />} onClick={openCreateRole}>
                  新建角色
                </Button>
                <Table
                  size="small"
                  rowKey="id"
                  pagination={false}
                  dataSource={roles}
                  columns={[
                    { title: '角色编码', dataIndex: 'code', width: 150, render: (v: string) => <Text code>{v}</Text> },
                    { title: '角色名称', dataIndex: 'name', width: 140 },
                    { title: '关联人数', dataIndex: 'userCount', width: 90 },
                    {
                      title: '授权权限点',
                      render: (_, r) => (
                        <Space wrap size={4}>
                          {r.permissions.map((p) => (
                            <Tag key={p} color={p === '*' ? 'purple' : 'cyan'}>{p}</Tag>
                          ))}
                        </Space>
                      ),
                    },
                    {
                      title: '操作',
                      width: 100,
                      render: (_, r) => (
                        <Button size="small" type="primary" ghost onClick={() => openEditRole(r)}>
                          编辑权限
                        </Button>
                      ),
                    },
                  ]}
                />
              </Space>
            ),
          },
          {
            key: 'audit',
            label: (
              <span>
                <AuditOutlined /> 安全审计日志 ({auditLogs.length})
              </span>
            ),
            children: (
              <Table
                size="small"
                rowKey="id"
                pagination={{ pageSize: 15 }}
                dataSource={auditLogs}
                columns={[
                  { title: '时间', dataIndex: 'createdAt', width: 185, render: (v: string) => v?.replace('T', ' ').slice(0, 19) },
                  { title: '操作人', dataIndex: 'actorName', width: 100 },
                  { title: '动作', dataIndex: 'action', width: 170, render: (v: string) => <Tag color="blue">{v}</Tag> },
                  { title: '资源', render: (_, r) => `${r.resourceType}#${r.resourceId}`, width: 140 },
                  { title: '变更详情', dataIndex: 'afterJson', ellipsis: true },
                  { title: '客户端 IP', dataIndex: 'clientIp', width: 120 },
                ]}
              />
            ),
          },
        ]}
      />

      {/* 新建/编辑用户弹窗 */}
      <Modal
        open={userModalOpen}
        title={editingUser ? `编辑用户：${editingUser.username}` : '新建用户账号'}
        onCancel={() => setUserModalOpen(false)}
        onOk={() => userForm.submit()}
      >
        <Form form={userForm} layout="vertical" onFinish={handleSaveUser}>
          {!editingUser && (
            <>
              <Form.Item label="登录账号" name="username" rules={[{ required: true }]}>
                <Input placeholder="如 doc03" />
              </Form.Item>
              <Form.Item label="初始密码" name="password" rules={[{ required: true, min: 6 }]}>
                <Input.Password placeholder="至少 6 位" />
              </Form.Item>
            </>
          )}
          <Form.Item label="绑定医院员工" name="staffId">
            <Select
              allowClear
              showSearch
              optionFilterProp="label"
              placeholder="选择员工工号与姓名"
              options={staffList.map((s) => ({
                value: s.id,
                label: `${s.staffNo} · ${s.name} (${s.deptName || '无科室'})`,
              }))}
            />
          </Form.Item>
          <Form.Item label="分配角色" name="roleIds" rules={[{ required: true, message: '请至少选择一个角色' }]}>
            <Select
              mode="multiple"
              options={roles.map((r) => ({ value: r.id, label: `${r.name} (${r.code})` }))}
            />
          </Form.Item>
          {editingUser && (
            <Space size={24}>
              <Form.Item label="启用账号" name="isActive" valuePropName="checked">
                <Switch />
              </Form.Item>
              <Form.Item label="锁定账号" name="isLocked" valuePropName="checked">
                <Switch />
              </Form.Item>
            </Space>
          )}
        </Form>
      </Modal>

      {/* 重置密码弹窗 */}
      <Modal
        open={Boolean(resetUser)}
        title={`重置密码：${resetUser?.username ?? ''}`}
        onCancel={() => setResetUser(null)}
        onOk={handleResetPassword}
      >
        <Input.Password value={newPwd} onChange={(e) => setNewPwd(e.target.value)} placeholder="输入新密码（至少 6 位）" />
      </Modal>

      {/* 新建/编辑角色权限矩阵弹窗 */}
      <Modal
        open={roleModalOpen}
        width={680}
        title={editingRole ? `编辑角色权限：${editingRole.name}` : '新建角色'}
        onCancel={() => setRoleModalOpen(false)}
        onOk={() => roleForm.submit()}
      >
        <Form form={roleForm} layout="vertical" onFinish={handleSaveRole}>
          <Space style={{ width: '100%' }}>
            <Form.Item label="角色编码" name="code" rules={[{ required: true }]}>
              <Input disabled={Boolean(editingRole)} placeholder="如 ROLE_FINANCE" />
            </Form.Item>
            <Form.Item label="角色名称" name="name" rules={[{ required: true }]}>
              <Input placeholder="如 财务科" />
            </Form.Item>
          </Space>
          <Form.Item label="功能与接口权限点" name="permissions">
            <Checkbox.Group style={{ width: '100%' }}>
              {permGroups.map((g) => (
                <div key={g} style={{ marginBottom: 10 }}>
                  <Divider orientation="left" style={{ margin: '6px 0' }}>{g}</Divider>
                  <Space wrap size={[16, 8]}>
                    {permissions
                      .filter((p) => p.group === g)
                      .map((p) => (
                        <Checkbox key={p.code} value={p.code}>
                          {p.name} <Text type="secondary" style={{ fontSize: 12 }}>({p.code})</Text>
                        </Checkbox>
                      ))}
                  </Space>
                </div>
              ))}
            </Checkbox.Group>
          </Form.Item>
        </Form>
      </Modal>
    </Card>
  );
}
