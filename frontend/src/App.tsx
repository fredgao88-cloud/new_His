import { useEffect, useState } from 'react';
import {
  Alert,
  Avatar,
  Badge,
  Button,
  ConfigProvider,
  Dropdown,
  Form,
  Input,
  Space,
  Tabs,
  Tag,
  Tooltip,
  Typography,
  message,
  theme,
} from 'antd';
import { ProLayout } from '@ant-design/pro-components';
import zhCN from 'antd/locale/zh_CN';
import {
  AccountBookOutlined,
  ApiOutlined,
  CheckCircleFilled,
  CompressOutlined,
  ContactsOutlined,
  DashboardOutlined,
  DatabaseOutlined,
  ExpandOutlined,
  FileTextOutlined,
  LockOutlined,
  LogoutOutlined,
  MedicineBoxOutlined,
  SafetyCertificateOutlined,
  SolutionOutlined,
  TeamOutlined,
  UserAddOutlined,
  UserOutlined,
} from '@ant-design/icons';
import {
  apiFetch,
  DepartmentItem,
  getStoredToken,
  hasAnyPermission,
  HealthResponse,
  LoginResponse,
  setStoredToken,
  UserProfile,
  WardItem,
} from './api/client';
import DashboardView from './views/DashboardView';
import PatientArchiveView, { ArchivePatientItem } from './views/PatientArchiveView';
import MasterDataView from './views/MasterDataView';
import OutpatientRegView from './views/OutpatientRegView';
import OutpatientWorkbenchView from './views/OutpatientWorkbenchView';
import OutpatientBillingPharmacyView from './views/OutpatientBillingPharmacyView';
import IntegrationView from './views/IntegrationView';
import InpatientNurseView from './views/InpatientNurseView';
import InpatientDoctorView from './views/InpatientDoctorView';
import EmrWorkbenchView from './views/EmrWorkbenchView';
import RbacAdminView from './views/RbacAdminView';
import ClinicalPrintModal from './components/ClinicalPrintModal';

const { Title, Text } = Typography;

interface NavMeta {
  key: string;
  label: string;
  icon: React.ReactNode;
  requiredPerms?: string[];
}

const ALL_PAGES: Record<string, NavMeta> = {
  dashboard: { key: 'dashboard', label: '临床总览', icon: <DashboardOutlined /> },
  patients: { key: 'patients', label: '患者检索与建档', icon: <ContactsOutlined />, requiredPerms: ['op:register', 'op:consult', 'ip:admit'] },
  'op-reg': { key: 'op-reg', label: '门诊挂号', icon: <UserAddOutlined />, requiredPerms: ['op:register'] },
  'op-doc': { key: 'op-doc', label: '门诊医生工作站', icon: <MedicineBoxOutlined />, requiredPerms: ['op:consult', 'op:rx'] },
  billing: { key: 'billing', label: '收费与药房发退药', icon: <AccountBookOutlined />, requiredPerms: ['op:settle', 'op:refund', 'pharmacy:dispense', 'pharmacy:return'] },
  'ip-nurse': { key: 'ip-nurse', label: '住院护士站与结算', icon: <TeamOutlined />, requiredPerms: ['ip:admit', 'ip:deposit', 'ip:enter_ward', 'ip:order_verify', 'ip:order_execute', 'ip:discharge_settle'] },
  'ip-doc': { key: 'ip-doc', label: '住院医生工作站', icon: <SolutionOutlined />, requiredPerms: ['ip:order'] },
  emr: { key: 'emr', label: '核心病历与体温单', icon: <FileTextOutlined />, requiredPerms: ['emr:write', 'emr:sign', 'ip:vitals'] },
  integration: { key: 'integration', label: '医保/LIS/硬件适配', icon: <ApiOutlined />, requiredPerms: ['yb:reconcile', 'lis:read'] },
  'master-data': { key: 'master-data', label: '基础字典与组套', icon: <DatabaseOutlined />, requiredPerms: ['dict:manage', 'op:consult', 'ip:order', 'inventory:read'] },
  rbac: { key: 'rbac', label: '权限与审计管理', icon: <SafetyCertificateOutlined />, requiredPerms: ['rbac:manage'] },
};

const QUICK_ROLES = [
  { label: '张中医(医生)', username: 'doc01' },
  { label: '李消化(医生)', username: 'doc02' },
  { label: '韩雪敏(护士)', username: 'nurse01' },
  { label: '王收费(收费)', username: 'cashier01' },
  { label: '赵药师(药房)', username: 'pharm01' },
  { label: '管理员', username: 'admin' },
];

export default function App() {
  const [health, setHealth] = useState<HealthResponse | null>(null);
  const [healthError, setHealthError] = useState<string | null>(null);
  const [user, setUser] = useState<UserProfile | null>(null);
  const [departments, setDepartments] = useState<DepartmentItem[]>([]);
  const [wards, setWards] = useState<WardItem[]>([]);
  const [loading, setLoading] = useState(false);

  const [compactMode, setCompactMode] = useState(false);
  const [fontSizeLevel, setFontSizeLevel] = useState<'normal' | 'large'>('normal');
  const [openTabs, setOpenTabs] = useState<string[]>(['dashboard']);
  const [activeKey, setActiveKey] = useState<string>('dashboard');
  const [pendingRegPatient, setPendingRegPatient] = useState<ArchivePatientItem | null>(null);
  const [loginForm] = Form.useForm();

  const loadHealth = async () => {
    try {
      const h = await apiFetch<HealthResponse>('/health');
      setHealth(h);
      setHealthError(null);
    } catch (e) {
      setHealthError(e instanceof Error ? e.message : '后端服务未连通');
    }
  };

  const loadWorkspaceData = async () => {
    const [me, depts, wardList] = await Promise.all([
      apiFetch<UserProfile>('/api/v1/auth/me'),
      apiFetch<DepartmentItem[]>('/api/v1/sys/departments'),
      apiFetch<WardItem[]>('/api/v1/sys/wards'),
    ]);
    setUser(me);
    setDepartments(depts);
    setWards(wardList);
  };

  useEffect(() => {
    void loadHealth();
    if (getStoredToken()) {
      void loadWorkspaceData().catch(() => {
        setStoredToken(null);
        setUser(null);
      });
    }
  }, []);

  const navigateTo = (key: string) => {
    if (!ALL_PAGES[key]) return;
    setOpenTabs((prev) => (prev.includes(key) ? prev : [...prev, key]));
    setActiveKey(key);
  };

  const closeTab = (targetKey: string) => {
    if (targetKey === 'dashboard') return;
    setOpenTabs((prev) => {
      const next = prev.filter((k) => k !== targetKey);
      if (activeKey === targetKey) {
        setActiveKey(next[next.length - 1] || 'dashboard');
      }
      return next;
    });
  };

  const handleLogin = async (values: { username: string; password: string }) => {
    setLoading(true);
    try {
      const resp = await apiFetch<LoginResponse>('/api/v1/auth/login', {
        method: 'POST',
        body: JSON.stringify(values),
      });
      setStoredToken(resp.accessToken);
      setUser(resp.user);
      await loadWorkspaceData();
      setOpenTabs(['dashboard']);
      setActiveKey('dashboard');
      message.success(`欢迎登录，${resp.user.displayName}`);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '登录失败');
    } finally {
      setLoading(false);
    }
  };

  const handleLogout = () => {
    setStoredToken(null);
    setUser(null);
    setDepartments([]);
    setWards([]);
  };

  const renderPage = (key: string) => {
    if (!user) return null;
    switch (key) {
      case 'dashboard':
        return <DashboardView user={user} departments={departments} wards={wards} onNavigate={navigateTo} />;
      case 'patients':
        return (
          <PatientArchiveView
            onGoRegister={(pat) => {
              setPendingRegPatient(pat);
              navigateTo('op-reg');
            }}
          />
        );
      case 'op-reg':
        return (
          <OutpatientRegView
            departments={departments}
            initialPatient={pendingRegPatient}
            onInitialPatientConsumed={() => setPendingRegPatient(null)}
          />
        );
      case 'op-doc':
        return <OutpatientWorkbenchView departments={departments} wards={wards} />;
      case 'billing':
        return <OutpatientBillingPharmacyView />;
      case 'ip-nurse':
        return <InpatientNurseView wards={wards} />;
      case 'ip-doc':
        return <InpatientDoctorView />;
      case 'emr':
        return <EmrWorkbenchView />;
      case 'integration':
        return <IntegrationView />;
      case 'master-data':
        return <MasterDataView />;
      case 'rbac':
        return <RbacAdminView />;
      default:
        return null;
    }
  };

  const baseFontSize = fontSizeLevel === 'large' ? 16 : compactMode ? 14 : 15;
  const antdTheme = {
    algorithm: compactMode ? theme.compactAlgorithm : theme.defaultAlgorithm,
    token: {
      colorPrimary: '#0f6cbd',
      colorInfo: '#0f6cbd',
      colorSuccess: '#16a34a',
      borderRadius: 6,
      fontSize: baseFontSize,
      fontSizeSM: baseFontSize - 1,
      fontSizeLG: baseFontSize + 2,
    },
  };

  if (!user) {
    return (
      <ConfigProvider locale={zhCN} theme={antdTheme}>
        <div className="his-login-shell">
          <div className="his-login-hero">
            <div>
              <Space size={10}>
                <MedicineBoxOutlined style={{ fontSize: 28, color: '#7dd3fc' }} />
                <span style={{ fontSize: 20, fontWeight: 700, letterSpacing: 0.5 }}>NEW HIS · 智慧临床工作台</span>
              </Space>
              <div style={{ marginTop: 64, maxWidth: 460 }}>
                <Title level={1} style={{ color: '#ffffff', marginBottom: 16, fontWeight: 700, lineHeight: 1.25 }}>
                  以临床效率为核心的新一代医院信息系统
                </Title>
                <Text style={{ color: 'rgba(255,255,255,0.85)', fontSize: 15, lineHeight: 1.8 }}>
                  一体化患者工作台 · 门诊/住院全闭环 · 护士站医嘱审核执行重构 · 两阶段 FEFO 药房库存 · 国家医保 TestMS 与现网 LIS 深度适配
                </Text>
              </div>
            </div>

            <Space direction="vertical" size={10}>
              <Space size={12}>
                <Tag color="rgba(255,255,255,0.16)" style={{ color: '#fff', border: '1px solid rgba(255,255,255,0.28)', padding: '3px 10px' }}>
                  .NET 8 LTS 模块化单体
                </Tag>
                <Tag color="rgba(255,255,255,0.16)" style={{ color: '#fff', border: '1px solid rgba(255,255,255,0.28)', padding: '3px 10px' }}>
                  PostgreSQL 16 事务强一致
                </Tag>
                <Tag color="rgba(255,255,255,0.16)" style={{ color: '#fff', border: '1px solid rgba(255,255,255,0.28)', padding: '3px 10px' }}>
                  Ant Design Pro
                </Tag>
              </Space>
              <Text style={{ color: 'rgba(255,255,255,0.68)', fontSize: 12 }}>
                V0.4 封版开发基线 · 01中医科 & 消化内科定向交付
              </Text>
            </Space>
          </div>

          <div className="his-login-panel">
            <div className="his-login-card">
              <Space direction="vertical" size={18} style={{ width: '100%' }}>
                <div>
                  <Title level={3} style={{ margin: 0, color: '#0f172a' }}>账号登录</Title>
                  <Text type="secondary">请使用医院员工账号登录临床工作台</Text>
                </div>

                {health ? (
                  <Alert
                    type="success"
                    showIcon
                    icon={<CheckCircleFilled />}
                    message={`服务在线 · PostgreSQL 已就绪（${health.tableCount} 张表）`}
                  />
                ) : healthError ? (
                  <Alert type="error" showIcon message={`后端未连通：${healthError}`} />
                ) : null}

                <Form
                  form={loginForm}
                  layout="vertical"
                  size="large"
                  initialValues={{ username: 'doc01', password: '' }}
                  onFinish={handleLogin}
                >
                  <Form.Item
                    label="员工账号"
                    name="username"
                    rules={[{ required: true, message: '请输入账号' }]}
                  >
                    <Input prefix={<UserOutlined />} placeholder="请输入工号/账号" />
                  </Form.Item>
                  <Form.Item
                    label="登录密码"
                    name="password"
                    rules={[{ required: true, message: '请输入密码' }]}
                  >
                    <Input.Password prefix={<LockOutlined />} placeholder="开发环境默认：NewHis@2026" />
                  </Form.Item>
                  <Button type="primary" htmlType="submit" block loading={loading} style={{ height: 42, fontWeight: 600 }}>
                    登录工作台
                  </Button>
                </Form>

                <div>
                  <Text type="secondary" style={{ fontSize: 12, display: 'block', marginBottom: 8 }}>
                    开发环境一键填充角色（密码自动填入 NewHis@2026）：
                  </Text>
                  <Space wrap size={6}>
                    {QUICK_ROLES.map((r) => (
                      <Tag
                        key={r.username}
                        color="blue"
                        style={{ cursor: 'pointer', margin: 0 }}
                        onClick={() => loginForm.setFieldsValue({ username: r.username, password: 'NewHis@2026' })}
                      >
                        {r.label}
                      </Tag>
                    ))}
                  </Space>
                </div>
              </Space>
            </div>
          </div>
        </div>
      </ConfigProvider>
    );
  }

  return (
    <ConfigProvider locale={zhCN} theme={antdTheme}>
      <ProLayout
        key={`${user.userId}-${(user.permissions ?? []).length}`}
        title="新 HIS 工作台"
        logo={<MedicineBoxOutlined style={{ fontSize: 22, color: '#0f6cbd' }} />}
        layout="mix"
        fixedHeader
        fixSiderbar
        siderWidth={210}
        contentWidth="Fluid"
        token={{
          header: {
            colorBgHeader: '#ffffff',
            heightLayoutHeader: 56,
          },
          sider: {
            colorMenuBackground: '#ffffff',
            colorTextMenu: '#334155',
            colorTextMenuSelected: '#0f6cbd',
            colorBgMenuItemSelected: '#eff6ff',
          },
          pageContainer: {
            paddingBlockPageContainerContent: 14,
            paddingInlinePageContainerContent: 16,
          },
        }}
        location={{ pathname: `/${activeKey}` }}
        route={{
          path: '/',
          routes: [
            { path: '/dashboard', name: '临床总览', icon: <DashboardOutlined /> },
            hasAnyPermission(user, ALL_PAGES.patients.requiredPerms)
              ? { path: '/patients', name: '患者检索与建档', icon: <ContactsOutlined /> }
              : null,
            {
              path: '/op',
              name: '门诊业务',
              icon: <MedicineBoxOutlined />,
              routes: [
                hasAnyPermission(user, ALL_PAGES['op-reg'].requiredPerms) ? { path: '/op-reg', name: '门诊挂号', icon: <UserAddOutlined /> } : null,
                hasAnyPermission(user, ALL_PAGES['op-doc'].requiredPerms) ? { path: '/op-doc', name: '门诊医生工作站', icon: <MedicineBoxOutlined /> } : null,
                hasAnyPermission(user, ALL_PAGES.billing.requiredPerms) ? { path: '/billing', name: '收费与药房发退药', icon: <AccountBookOutlined /> } : null,
              ].filter(Boolean),
            },
            {
              path: '/ip',
              name: '住院业务',
              icon: <TeamOutlined />,
              routes: [
                hasAnyPermission(user, ALL_PAGES['ip-nurse'].requiredPerms) ? { path: '/ip-nurse', name: '住院护士站与结算', icon: <TeamOutlined /> } : null,
                hasAnyPermission(user, ALL_PAGES['ip-doc'].requiredPerms) ? { path: '/ip-doc', name: '住院医生工作站', icon: <SolutionOutlined /> } : null,
                hasAnyPermission(user, ALL_PAGES.emr.requiredPerms) ? { path: '/emr', name: '核心病历与体温单', icon: <FileTextOutlined /> } : null,
              ].filter(Boolean),
            },
            {
              path: '/sys',
              name: '医保与基础平台',
              icon: <SafetyCertificateOutlined />,
              routes: [
                hasAnyPermission(user, ALL_PAGES.integration.requiredPerms) ? { path: '/integration', name: '医保/LIS/硬件适配', icon: <ApiOutlined /> } : null,
                hasAnyPermission(user, ALL_PAGES['master-data'].requiredPerms) ? { path: '/master-data', name: '基础字典与组套', icon: <DatabaseOutlined /> } : null,
                hasAnyPermission(user, ALL_PAGES.rbac.requiredPerms) ? { path: '/rbac', name: '权限与审计管理', icon: <SafetyCertificateOutlined /> } : null,
              ].filter(Boolean),
            },
          ].filter((g): g is NonNullable<typeof g> => g !== null && (!('routes' in g) || !g.routes || g.routes.length > 0)),
        }}
        menu={{ defaultOpenAll: true }}
        menuItemRender={(item, dom) => (
          <div
            onClick={() => {
              const k = (item.path || '').replace(/^\//, '');
              if (ALL_PAGES[k]) navigateTo(k);
            }}
          >
            {dom}
          </div>
        )}
        actionsRender={() => [
          health && (
            <Tag key="db" color="success" style={{ margin: 0 }}>
              <Badge status="processing" color="#16a34a" /> PG 16 · {health.tableCount} 表
            </Tag>
          ),
          <Tooltip key="fontsize" title={fontSizeLevel === 'large' ? '切换为标准字号 (15px)' : '切换为大字号 (16px)'}>
            <Button
              size="small"
              type="text"
              onClick={() => setFontSizeLevel((v) => (v === 'large' ? 'normal' : 'large'))}
            >
              {fontSizeLevel === 'large' ? '字号: 大' : '字号: 标准'}
            </Button>
          </Tooltip>,
          <Tooltip key="density" title={compactMode ? '切换为标准间距' : '切换为高密度临床模式'}>
            <Button
              size="small"
              type="text"
              icon={compactMode ? <ExpandOutlined /> : <CompressOutlined />}
              onClick={() => setCompactMode((v) => !v)}
            >
              {compactMode ? '高密度' : '标准'}
            </Button>
          </Tooltip>,
        ]}
        avatarProps={{
          render: () => (
            <Dropdown
              menu={{
                items: [
                  { key: 'role', label: `${user.deptName || '全院'} · ${user.roles.join(', ')}`, disabled: true },
                  { type: 'divider' },
                  { key: 'logout', icon: <LogoutOutlined />, label: '退出登录', danger: true, onClick: handleLogout },
                ],
              }}
            >
              <Space style={{ cursor: 'pointer' }}>
                <Avatar size="small" style={{ backgroundColor: '#0f6cbd' }}>
                  {user.displayName.slice(0, 1)}
                </Avatar>
                <span style={{ fontWeight: 500, color: '#0f172a' }}>{user.displayName}</span>
              </Space>
            </Dropdown>
          ),
        }}
      >
        {/* 多页签工作台 TabBar */}
        <div className="his-tab-bar">
          <Tabs
            type="editable-card"
            hideAdd
            size="small"
            activeKey={activeKey}
            onChange={setActiveKey}
            onEdit={(targetKey, action) => {
              if (action === 'remove' && typeof targetKey === 'string') {
                closeTab(targetKey);
              }
            }}
            items={openTabs.map((k) => ({
              key: k,
              closable: k !== 'dashboard',
              label: (
                <Space size={6}>
                  {ALL_PAGES[k]?.icon}
                  <span>{ALL_PAGES[k]?.label}</span>
                </Space>
              ),
            }))}
          />
        </div>

        {/* 保持已打开页签活跃，切换零延迟不丢表单状态 */}
        <div style={{ padding: '14px 16px 24px' }}>
          {openTabs.map((k) => (
            <div key={k} style={{ display: k === activeKey ? 'block' : 'none' }}>
              {renderPage(k)}
            </div>
          ))}
        </div>
        <ClinicalPrintModal />
      </ProLayout>
    </ConfigProvider>
  );
}
