import { useEffect, useMemo, useRef, useState } from 'react';
import {
  Alert,
  Button,
  Card,
  Col,
  Descriptions,
  Empty,
  Form,
  Input,
  InputNumber,
  Modal,
  Popconfirm,
  Row,
  Select,
  Space,
  Spin,
  Table,
  Tag,
  Tooltip,
  Typography,
  message,
} from 'antd';
import type { InputRef } from 'antd';
import {
  CodeOutlined,
  CreditCardOutlined,
  EditOutlined,
  IdcardOutlined,
  PlusOutlined,
  QrcodeOutlined,
  ReloadOutlined,
  SearchOutlined,
  SwapOutlined,
} from '@ant-design/icons';
import { apiFetch, DepartmentItem } from '../api/client';

const { Text } = Typography;

const AGENT_URL = 'http://127.0.0.1:18180';
const AGENT_TOKEN = 'newhis-local-agent-dev-token';

const INSUTYPE_MAP: Record<string, string> = {
  '310': '职工基本医疗保险',
  '320': '公务员医疗补助',
  '330': '大额医疗费用补助',
  '340': '离休人员医疗保障',
  '390': '城乡居民基本医疗保险',
  '392': '城乡居民大病医疗保险',
  '410': '长期护理保险',
  '510': '生育保险',
  EMPLOYEE: '职工基本医疗保险',
  RESIDENT: '城乡居民基本医疗保险',
};

const PSN_CERT_TYPE_MAP: Record<string, string> = {
  '01': '居民身份证',
  '02': '军官证',
  '03': '港澳台居民居住证',
  '04': '护照',
  '90': '其他证件',
};

const PSN_INSU_STAS_MAP: Record<string, { label: string; color: string }> = {
  '1': { label: '正常参保', color: 'green' },
  '2': { label: '暂停参保', color: 'red' },
  '3': { label: '终止参保', color: 'default' },
  '4': { label: '未参保', color: 'orange' },
};

const PSN_TYPE_MAP: Record<string, string> = {
  '1101': '在职',
  '1102': '灵活就业',
  '1103': '农民工',
  '1201': '退休',
  '1202': '退职',
  '1203': '离休',
  '1403': '城乡居民',
  '1404': '大学生',
  '1501': '居民',
  '19': '城乡居民',
};

const NATY_MAP: Record<string, string> = {
  '01': '汉族',
  '02': '蒙古族',
  '03': '回族',
  '04': '藏族',
  '05': '维吾尔族',
  '11': '满族',
};

const MED_TYPE_MAP: Record<string, string> = {
  '11': '普通门诊',
  '9110': '住院前门诊',
  '14': '门诊慢特病',
  '12': '门诊急诊',
  '98': '账户共济',
};

const VISIT_TYPE_MAP: Record<string, string> = {
  NORMAL: '普通号',
  EXPERT: '专家号',
  EMERGENCY: '急诊/绿色通道',
};

const REG_TYPE_PRESETS = [
  { key: 'NORMAL_0', label: '普通门诊 (¥0)', visitType: 'NORMAL', regFee: 0 },
  { key: 'GENERAL_10', label: '一般诊疗费 (¥10)', visitType: 'NORMAL', regFee: 10 },
  { key: 'EXPERT_200', label: '专家门诊 (¥200)', visitType: 'EXPERT', regFee: 200 },
  { key: 'CONSULT_200', label: '专家会诊 (¥200)', visitType: 'EXPERT', regFee: 200 },
  { key: 'GREEN_0', label: '绿色通道 (¥0)', visitType: 'EMERGENCY', regFee: 0 },
  { key: 'CHECKUP_0', label: '体检 (¥0)', visitType: 'NORMAL', regFee: 0 },
];

function formatInsutype(code?: string | null) {
  if (!code) return '-';
  const name = INSUTYPE_MAP[code];
  return name ? `${name} (${code})` : code;
}

function formatGend(code?: string | null) {
  if (code === '1' || code === 'M') return '男';
  if (code === '2' || code === 'F') return '女';
  return code || '-';
}

function formatNaty(code?: string | null) {
  if (!code) return '-';
  const name = NATY_MAP[code];
  return name ? `${name} (${code})` : code;
}

function formatCertType(code?: string | null) {
  if (!code) return '-';
  const name = PSN_CERT_TYPE_MAP[code];
  return name ? `${name} (${code})` : code;
}

function formatPsnType(code?: string | null) {
  if (!code) return '-';
  const name = PSN_TYPE_MAP[code];
  return name ? `${name} (${code})` : code;
}

function calcAge(birthDate?: string | null) {
  if (!birthDate) return null;
  const d = new Date(birthDate);
  if (Number.isNaN(d.getTime())) return null;
  const now = new Date();
  let age = now.getFullYear() - d.getFullYear();
  const m = now.getMonth() - d.getMonth();
  if (m < 0 || (m === 0 && now.getDate() < d.getDate())) age -= 1;
  return age >= 0 ? `${age}岁` : null;
}

function formatDateOnly(val?: string | null) {
  if (!val) return '-';
  return val.length >= 10 ? val.slice(0, 10) : val;
}

function formatTimeShort(val?: string | null) {
  if (!val) return '-';
  const d = new Date(val);
  if (Number.isNaN(d.getTime())) return val;
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

interface PatientItem {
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

interface StaffItem {
  id: number;
  staffNo: string;
  name: string;
  staffType: string;
  title?: string | null;
  deptId?: number | null;
  deptName?: string | null;
  isActive: boolean;
}

interface Yb1101BaseInfo {
  psnNo: string | null;
  psnCertType: string | null;
  certno: string | null;
  psnName: string | null;
  gend: string | null;
  naty: string | null;
  brdy: string | null;
  age: string | null;
  expContent: string | null;
}

interface Yb1101InsuInfo {
  balc: number;
  insutype: string | null;
  psnType: string | null;
  psnInsuStas: string | null;
  psnInsuDate: string | null;
  pausInsuDate: string | null;
  cvlservFlag: string | null;
  insuplcAdmdvs: string | null;
  empName: string | null;
  psnMgtcode: string | null;
  expContent: string | null;
}

interface Yb1101IdetInfo {
  psnIdetType: string | null;
  psnTypeLv: string | null;
  memo: string | null;
  begntime: string | null;
  endtime: string | null;
}

interface Yb1101Snapshot {
  msgId: string;
  queriedAt?: string;
  baseinfo: Yb1101BaseInfo | null;
  insuinfo: Yb1101InsuInfo[];
  idetinfo: Yb1101IdetInfo[];
  rawOutput?: unknown;
}

interface ModalCardResult extends Yb1101Snapshot {
  psnNo: string | null;
  insutype: string | null;
  rawInsutype: string | null;
  insuplcAdmdvs: string | null;
  feeType: string;
  balance: number;
  certType: '01' | '02' | '03';
  certNo: string;
  cardSn: string;
  cardAddress?: string | null;
}

interface WaitlistItem {
  id: number;
  regNo: string;
  patientId: number;
  mrn: string;
  patientName: string;
  gender: string;
  birthDate?: string | null;
  idCardNo?: string | null;
  phone?: string | null;
  address?: string | null;
  ybPsnNo?: string | null;
  deptId: number;
  deptName: string;
  doctorStaffId?: number | null;
  doctorName?: string | null;
  visitType: string;
  feeType: string;
  ybMdtrtId?: string | null;
  ybMedType?: string | null;
  ybInsutype?: string | null;
  ybInsuplcAdmdvs?: string | null;
  regFee: number;
  regDate: string;
  regStatus: string;
  consultStatus: string;
  createdAt?: string;
  primaryDiagName?: string | null;
  rowVersion: number;
  allowedActions: string[];
  disabledReasons: Record<string, string>;
}

type CardModalMode = 'ID_CARD' | 'YB_CARD' | 'EC_CODE';

export default function OutpatientRegView({
  departments,
  initialPatient,
  onInitialPatientConsumed,
}: {
  departments: DepartmentItem[];
  initialPatient?: PatientItem | null;
  onInitialPatientConsumed?: () => void;
}) {
  const [staffList, setStaffList] = useState<StaffItem[]>([]);
  const [waitlist, setWaitlist] = useState<WaitlistItem[]>([]);
  const [listFilter, setListFilter] = useState('');
  const [selectedRegId, setSelectedRegId] = useState<number | null>(null);

  // 右侧详情对应的最近一次 1101 快照
  const [detailYbLoading, setDetailYbLoading] = useState(false);
  const [detailYbSnapshot, setDetailYbSnapshot] = useState<Yb1101Snapshot | null>(null);
  const [detailShowRaw, setDetailShowRaw] = useState(false);

  // 刷卡挂号弹窗状态
  const [cardModalOpen, setCardModalOpen] = useState(false);
  const [cardModalMode, setCardModalMode] = useState<CardModalMode>('ID_CARD');
  const [cardReading, setCardReading] = useState(false);
  const [cardStatusAlert, setCardStatusAlert] = useState<{ type: 'info' | 'success' | 'warning' | 'error'; text: string } | null>(null);
  const [modalManualName, setModalManualName] = useState('');
  const [modalManualNo, setModalManualNo] = useState('');
  const [modalPatient, setModalPatient] = useState<PatientItem | null>(null);
  const [modalCardData, setModalCardData] = useState<ModalCardResult | null>(null);
  const [modalSelectedInsuIdx, setModalSelectedInsuIdx] = useState<number>(-1);
  const [modalShowRaw, setModalShowRaw] = useState(false);
  const [submittingReg, setSubmittingReg] = useState(false);

  // 无卡自费一步挂号弹窗
  const [selfPayOpen, setSelfPayOpen] = useState(false);
  const [selfPaySubmitting, setSelfPaySubmitting] = useState(false);

  // 补录患者电话/住址弹窗
  const [editPatOpen, setEditPatOpen] = useState(false);

  // 换医生 / 改挂弹窗
  const [reassignOpen, setReassignOpen] = useState(false);
  const [reassignSubmitting, setReassignSubmitting] = useState(false);

  const modalInputRef = useRef<InputRef>(null);
  const [regForm] = Form.useForm();
  const [selfPayForm] = Form.useForm();
  const [editPatForm] = Form.useForm();
  const [reassignForm] = Form.useForm();

  const currentFeeType = Form.useWatch('feeType', regForm) as string | undefined;
  const currentDeptId = Form.useWatch('deptId', regForm) as number | undefined;
  const selfPayDeptId = Form.useWatch('deptId', selfPayForm) as number | undefined;
  const reassignDeptId = Form.useWatch('deptId', reassignForm) as number | undefined;

  const clinicalDepts = useMemo(
    () => departments.filter((d) => ['BOTH', 'OUTPATIENT'].includes(d.deptType)),
    [departments],
  );

  const buildDoctorOptions = (deptId?: number) => {
    const doctors = staffList.filter(
      (s) => s.staffType === 'DOCTOR' || s.staffType === 'PHYSICIAN' || !s.staffType,
    );
    const pool = doctors.length > 0 ? doctors : staffList;
    const deptMatched = deptId ? pool.filter((s) => s.deptId === deptId) : [];
    const ordered = deptMatched.length > 0 ? [...deptMatched, ...pool.filter((s) => s.deptId !== deptId)] : pool;
    return ordered.map((s) => ({
      value: s.id,
      label: `${s.name}${s.deptName ? `（${s.deptName}）` : ''}${s.title ? ` · ${s.title}` : ''}`,
    }));
  };

  const modalDoctorOptions = useMemo(() => buildDoctorOptions(currentDeptId), [staffList, currentDeptId]);
  const selfPayDoctorOptions = useMemo(() => buildDoctorOptions(selfPayDeptId), [staffList, selfPayDeptId]);
  const reassignDoctorOptions = useMemo(() => buildDoctorOptions(reassignDeptId), [staffList, reassignDeptId]);

  const loadWaitlist = async (selectId?: number | null) => {
    const res = await apiFetch<{ items: WaitlistItem[] }>('/api/v1/outpatient/waitlist');
    setWaitlist(res.items);
    if (selectId) {
      setSelectedRegId(selectId);
    } else if (res.items.length > 0) {
      setSelectedRegId((prev) => (prev && res.items.some((r) => r.id === prev) ? prev : res.items[0].id));
    } else {
      setSelectedRegId(null);
    }
  };

  const loadStaff = async () => {
    try {
      const list = await apiFetch<StaffItem[]>('/api/v1/sys/staff');
      setStaffList(list.filter((s) => s.isActive));
    } catch {
      // ignore
    }
  };

  useEffect(() => {
    void loadWaitlist();
    void loadStaff();
  }, []);

  const filteredWaitlist = useMemo(() => {
    const kw = listFilter.trim().toLowerCase();
    if (!kw) return waitlist;
    return waitlist.filter(
      (r) =>
        r.patientName.toLowerCase().includes(kw) ||
        r.regNo.toLowerCase().includes(kw) ||
        r.mrn.toLowerCase().includes(kw) ||
        r.deptName.toLowerCase().includes(kw) ||
        (r.doctorName && r.doctorName.toLowerCase().includes(kw)),
    );
  }, [waitlist, listFilter]);

  const selectedReg = useMemo(
    () => waitlist.find((r) => r.id === selectedRegId) ?? null,
    [waitlist, selectedRegId],
  );

  // 点击左侧患者时，自动加载其最近一次医保 1101 全量返回快照
  useEffect(() => {
    if (!selectedReg) {
      setDetailYbSnapshot(null);
      return;
    }
    let cancelled = false;
    setDetailShowRaw(false);
    setDetailYbLoading(true);
    void apiFetch<{
      found: boolean;
      msgId?: string;
      queriedAt?: string;
      baseinfo?: Yb1101BaseInfo | null;
      insuinfo?: Yb1101InsuInfo[];
      idetinfo?: Yb1101IdetInfo[];
      rawOutput?: unknown;
    }>(`/api/v1/integration/yb/latest-1101?patientId=${selectedReg.patientId}`)
      .then((res) => {
        if (cancelled) return;
        if (res.found) {
          setDetailYbSnapshot({
            msgId: res.msgId || '',
            queriedAt: res.queriedAt,
            baseinfo: res.baseinfo ?? null,
            insuinfo: res.insuinfo ?? [],
            idetinfo: res.idetinfo ?? [],
            rawOutput: res.rawOutput,
          });
        } else {
          setDetailYbSnapshot(null);
        }
      })
      .catch(() => {
        if (!cancelled) setDetailYbSnapshot(null);
      })
      .finally(() => {
        if (!cancelled) setDetailYbLoading(false);
      });
    return () => {
      cancelled = true;
    };
  }, [selectedReg?.id, selectedReg?.patientId]);

  // 如果从「患者检索与建档」点击「去挂号」跳转过来，自动打开弹窗并预填该患者
  useEffect(() => {
    if (!initialPatient) return;
    resetCardModal('ID_CARD');
    setModalPatient(initialPatient);
    setModalManualName(initialPatient.name || '');
    setModalManualNo(initialPatient.idCardNo || '');
    regForm.setFieldsValue({
      deptId: clinicalDepts[0]?.id,
      regTypePreset: 'NORMAL_0',
      visitType: 'NORMAL',
      feeType: initialPatient.defaultFeeType || 'SELF_PAY',
      ybMedType: '11',
      regFee: 0,
    });
    setCardStatusAlert({
      type: 'info',
      text: `已从患者档案带入「${initialPatient.name}」，可点击「查询医保 (1101)」获取最新医保信息或直接确认挂号。`,
    });
    setCardModalOpen(true);
    onInitialPatientConsumed?.();
  }, [initialPatient, onInitialPatientConsumed, clinicalDepts, regForm]);

  const resetCardModal = (mode: CardModalMode) => {
    setCardModalMode(mode);
    setCardStatusAlert(null);
    setModalManualName('');
    setModalManualNo('');
    setModalPatient(null);
    setModalCardData(null);
    setModalSelectedInsuIdx(-1);
    setModalShowRaw(false);
    regForm.setFieldsValue({
      deptId: clinicalDepts[0]?.id,
      doctorStaffId: undefined,
      regTypePreset: 'NORMAL_0',
      visitType: 'NORMAL',
      feeType: 'YB_LOCAL',
      ybMedType: '11',
      regFee: 0,
    });
  };

  /**
   * 统一调医保 1101 并将全量数据展示到弹窗内
   */
  const runYb1101InModal = async (
    certType: '01' | '02' | '03',
    certNo: string,
    cardSn = '',
    psnName?: string | null,
    cardAddress?: string | null,
  ) => {
    const res = await apiFetch<{
      msgId: string;
      patientId: number | null;
      autoCreated: boolean;
      patient: PatientItem | null;
      psnNo: string | null;
      insutype: string | null;
      rawInsutype?: string | null;
      insuplcAdmdvs: string | null;
      feeType: string;
      balance: number;
      selectedInsuIndex?: number;
      baseinfo?: Yb1101BaseInfo | null;
      insuinfo?: Yb1101InsuInfo[];
      idetinfo?: Yb1101IdetInfo[];
      rawOutput?: unknown;
    }>('/api/v1/integration/yb/read-card', {
      method: 'POST',
      body: JSON.stringify({
        requestId: crypto.randomUUID(),
        patientId: modalPatient && modalPatient.idCardNo === certNo ? modalPatient.id : null,
        mdtrtCertType: certType,
        mdtrtCertNo: certNo,
        cardSn,
        psnName: psnName?.trim() || null,
      }),
    });

    const insuList = res.insuinfo ?? [];
    const defaultIdx =
      typeof res.selectedInsuIndex === 'number' && res.selectedInsuIndex >= 0
        ? res.selectedInsuIndex
        : insuList.length > 0
          ? 0
          : -1;

    const cardData: ModalCardResult = {
      msgId: res.msgId || '',
      psnNo: res.psnNo,
      insutype: res.insutype,
      rawInsutype: res.rawInsutype ?? res.insutype,
      insuplcAdmdvs: res.insuplcAdmdvs,
      feeType: res.feeType || 'YB_LOCAL',
      balance: res.balance ?? 0,
      certType,
      certNo,
      cardSn,
      cardAddress: cardAddress ?? null,
      baseinfo: res.baseinfo ?? null,
      insuinfo: insuList,
      idetinfo: res.idetinfo ?? [],
      rawOutput: res.rawOutput ?? null,
    };

    setModalCardData(cardData);
    setModalSelectedInsuIdx(defaultIdx);
    setModalShowRaw(false);
    if (res.patient) {
      setModalPatient(res.patient);
      setModalManualName(res.patient.name);
      setModalManualNo(res.patient.idCardNo || certNo);
    }
    regForm.setFieldsValue({
      feeType: res.feeType || 'YB_LOCAL',
      ybMedType: '11',
    });
    setCardStatusAlert({
      type: 'success',
      text: res.autoCreated
        ? `刷卡/查询成功！已自动建档（${res.patient?.mrn ?? ''}），共获取 ${insuList.length} 条参保信息，请核对下方数据后确认挂号。`
        : `刷卡/查询成功！已获取 ${res.baseinfo?.psnName || res.patient?.name || ''} 的全量医保信息（${insuList.length} 条参保记录）。`,
    });
  };

  /**
   * 触发本地硬件代理读身份证 / 读社保卡（在弹窗内执行）
   */
  const triggerHardwareReadInModal = async (mode: 'ID_CARD' | 'YB_CARD') => {
    setCardReading(true);
    setCardStatusAlert({
      type: 'info',
      text:
        mode === 'ID_CARD'
          ? '正在调用身份证读卡器，请将二代身份证放置在读卡设备上...'
          : '正在调用社保卡读卡器，请插入或放置实体社保卡...',
    });

    try {
      let agentRes: Response;
      try {
        agentRes = await fetch(`${AGENT_URL}/command`, {
          method: 'POST',
          headers: {
            'Content-Type': 'application/json',
            'X-Agent-Token': AGENT_TOKEN,
          },
          body: JSON.stringify({
            requestId: crypto.randomUUID(),
            commandType: mode === 'ID_CARD' ? 'READ_ID_CARD' : 'READ_YB_CARD',
          }),
        });
      } catch {
        setCardStatusAlert({
          type: 'warning',
          text:
            mode === 'ID_CARD'
              ? '未检测到本地读卡代理（127.0.0.1:18180）。如暂未接读卡器，可直接在下方输入「姓名 + 身份证号」点击查询医保 (1101)。'
              : '未检测到本地读卡代理（127.0.0.1:18180）。请启动 32 位硬件代理后点击「重新读社保卡」，或切换为身份证号手输查询。',
        });
        return;
      }

      if (!agentRes.ok) {
        setCardStatusAlert({ type: 'error', text: `本地硬件读卡代理返回异常（HTTP ${agentRes.status}）` });
        return;
      }

      const agentData = (await agentRes.json()) as {
        success?: boolean;
        ok?: boolean;
        detail?: string;
        message?: string;
        data?: { idCardNo?: string; cardNo?: string; cardSn?: string; name?: string; address?: string };
      };

      const idOrCardNo =
        mode === 'ID_CARD'
          ? agentData.data?.idCardNo || agentData.data?.cardNo || ''
          : agentData.data?.cardNo || agentData.data?.idCardNo || '';
      const cardSn = agentData.data?.cardSn || '';

      if ((!agentData.success && !agentData.ok) || !idOrCardNo) {
        setCardStatusAlert({
          type: 'warning',
          text:
            agentData.detail ||
            agentData.message ||
            (mode === 'ID_CARD'
              ? '未读取到身份证，请放好二代身份证后点击「重新读身份证」。'
              : '未读取到社保卡，请插好或放好社保卡后点击「重新读社保卡」。'),
        });
        return;
      }

      setModalManualNo(idOrCardNo);
      if (agentData.data?.name) setModalManualName(agentData.data.name);

      await runYb1101InModal(
        mode === 'ID_CARD' ? '02' : '03',
        idOrCardNo,
        cardSn,
        agentData.data?.name ?? null,
        agentData.data?.address ?? null,
      );
    } catch (e) {
      setCardStatusAlert({ type: 'error', text: e instanceof Error ? e.message : '读卡查询失败' });
    } finally {
      setCardReading(false);
    }
  };

  /**
   * 弹窗打开入口（点击顶部 读身份证 / 读社保卡 / 扫医保码）
   */
  const openCardModal = (mode: CardModalMode) => {
    resetCardModal(mode);
    setCardModalOpen(true);
    if (mode === 'ID_CARD' || mode === 'YB_CARD') {
      void triggerHardwareReadInModal(mode);
    } else {
      setCardStatusAlert({ type: 'info', text: '请用扫码枪扫描患者手机医保电子凭证二维码，扫完后回车查询。' });
      setTimeout(() => modalInputRef.current?.focus(), 100);
    }
  };

  const handleModalManualQuery = async () => {
    const no = modalManualNo.trim();
    const name = modalManualName.trim();
    const certType: '01' | '02' = cardModalMode === 'EC_CODE' ? '01' : '02';
    if (!no) {
      message.warning(certType === '01' ? '请扫描医保电子凭证码' : '请输入身份证号');
      return;
    }
    if (certType === '02' && !name) {
      message.warning('按身份证查询内蒙古医保(1101)时请同时输入姓名');
      return;
    }
    setCardReading(true);
    try {
      await runYb1101InModal(certType, no, '', name, null);
    } catch (e) {
      setCardStatusAlert({ type: 'error', text: e instanceof Error ? e.message : '医保 1101 查询失败' });
    } finally {
      setCardReading(false);
    }
  };

  const activeModalInsu: Yb1101InsuInfo | null =
    modalCardData && modalSelectedInsuIdx >= 0 && modalSelectedInsuIdx < modalCardData.insuinfo.length
      ? modalCardData.insuinfo[modalSelectedInsuIdx]
      : null;

  const modalInsuPaused = activeModalInsu !== null && activeModalInsu.psnInsuStas !== '1';

  const applyModalInsu = (idx: number) => {
    if (!modalCardData) return;
    setModalSelectedInsuIdx(idx);
    const chosen = modalCardData.insuinfo[idx];
    if (!chosen) return;
    const derivedFeeType =
      chosen.insuplcAdmdvs && !chosen.insuplcAdmdvs.startsWith('1502') ? 'YB_REMOTE' : 'YB_LOCAL';
    regForm.setFieldsValue({ feeType: derivedFeeType });
  };

  const handleConfirmModalRegister = async (values: {
    deptId: number;
    doctorStaffId?: number;
    visitType: string;
    feeType: string;
    ybMedType?: string;
    regFee: number;
  }) => {
    if (!modalPatient) {
      message.warning('请先刷卡或查询医保获取到患者信息');
      return;
    }
    setSubmittingReg(true);
    try {
      const isYb = values.feeType.startsWith('YB_');
      const chosenInsutype =
        activeModalInsu?.insutype || modalCardData?.rawInsutype || modalCardData?.insutype || modalPatient.ybInsutype || null;
      const chosenAdmdvs =
        activeModalInsu?.insuplcAdmdvs || modalCardData?.insuplcAdmdvs || modalPatient.ybInsuplcAdmdvs || null;

      const created = await apiFetch<{ id: number; regNo: string; ybMdtrtId?: string }>('/api/v1/outpatient/registrations', {
        method: 'POST',
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: JSON.stringify({
          patientId: modalPatient.id,
          deptId: values.deptId,
          doctorStaffId: values.doctorStaffId ?? null,
          visitType: values.visitType,
          feeType: values.feeType,
          regFee: values.regFee ?? 0,
          ybMedType: isYb ? values.ybMedType || '11' : null,
          ybInsutype: isYb ? chosenInsutype : null,
          ybInsuplcAdmdvs: isYb ? chosenAdmdvs : null,
          ybCertType: isYb ? modalCardData?.certType || (cardModalMode === 'YB_CARD' ? '03' : cardModalMode === 'EC_CODE' ? '01' : '02') : null,
          ybCertNo: isYb ? modalCardData?.certNo || modalPatient.idCardNo || null : null,
          ybCardSn: isYb ? modalCardData?.cardSn || null : null,
        }),
      });

      message.success(
        created.ybMdtrtId
          ? `医保挂号成功：${created.regNo}（医保就诊ID：${created.ybMdtrtId}）`
          : `挂号成功：${created.regNo}`,
      );
      setCardModalOpen(false);
      await loadWaitlist(created.id);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '挂号失败');
    } finally {
      setSubmittingReg(false);
    }
  };

  /**
   * 无卡自费一步挂号（自动建档 + 挂号）
   */
  const handleSelfPayRegister = async (values: {
    name: string;
    gender: string;
    idCardNo?: string;
    phone?: string;
    address?: string;
    deptId: number;
    doctorStaffId?: number;
    visitType: string;
    regFee: number;
  }) => {
    setSelfPaySubmitting(true);
    try {
      let patientId: number | null = null;
      if (values.idCardNo?.trim()) {
        const matched = await apiFetch<PatientItem[]>(
          `/api/v1/patients?q=${encodeURIComponent(values.idCardNo.trim())}&pageSize=5`,
        );
        const exact = matched.find((p) => p.idCardNo === values.idCardNo?.trim().toUpperCase());
        if (exact) patientId = exact.id;
      }

      if (!patientId) {
        const createdPat = await apiFetch<{ id: number; mrn: string; name: string }>('/api/v1/patients', {
          method: 'POST',
          headers: { 'Idempotency-Key': crypto.randomUUID() },
          body: JSON.stringify({
            name: values.name.trim(),
            gender: values.gender || 'M',
            idCardNo: values.idCardNo?.trim() || null,
            phone: values.phone?.trim() || null,
            address: values.address?.trim() || null,
            defaultFeeType: 'SELF_PAY',
          }),
        });
        patientId = createdPat.id;
      }

      const createdReg = await apiFetch<{ id: number; regNo: string }>('/api/v1/outpatient/registrations', {
        method: 'POST',
        headers: { 'Idempotency-Key': crypto.randomUUID() },
        body: JSON.stringify({
          patientId,
          deptId: values.deptId,
          doctorStaffId: values.doctorStaffId ?? null,
          visitType: values.visitType || 'NORMAL',
          feeType: 'SELF_PAY',
          regFee: values.regFee ?? 0,
        }),
      });

      message.success(`自费挂号成功：${createdReg.regNo}`);
      setSelfPayOpen(false);
      selfPayForm.resetFields();
      await loadWaitlist(createdReg.id);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '自费挂号失败');
    } finally {
      setSelfPaySubmitting(false);
    }
  };

  const handleCancelReg = async (row: WaitlistItem) => {
    try {
      await apiFetch(`/api/v1/outpatient/registrations/${row.id}/cancel`, {
        method: 'POST',
        body: JSON.stringify({ reason: '挂号窗口退号', rowVersion: row.rowVersion }),
      });
      message.success(`已退号作废：${row.regNo}`);
      await loadWaitlist(row.id);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '退号失败');
    }
  };

  const handleReassignSubmit = async (values: { deptId: number; doctorStaffId?: number; reason?: string }) => {
    if (!selectedReg) return;
    setReassignSubmitting(true);
    try {
      const res = await apiFetch<{
        id: number;
        regNo: string;
        reassignedMode: string;
        ybMdtrtId?: string;
        cancelledOldRegNo?: string;
      }>(`/api/v1/outpatient/registrations/${selectedReg.id}/reassign`, {
        method: 'POST',
        body: JSON.stringify({
          deptId: values.deptId,
          doctorStaffId: values.doctorStaffId ?? null,
          reason: values.reason || '挂号窗口改挂换医生',
          rowVersion: selectedReg.rowVersion,
        }),
      });
      message.success(
        res.reassignedMode === 'YB_CANCEL_AND_REREGISTER'
          ? `医保改挂成功：原号 ${res.cancelledOldRegNo} 已2202撤销，新号 ${res.regNo}（医保就诊ID：${res.ybMdtrtId ?? '-'}）`
          : `已修改挂号科室/医生：${res.regNo}`,
      );
      setReassignOpen(false);
      await loadWaitlist(res.id);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '改挂失败');
    } finally {
      setReassignSubmitting(false);
    }
  };

  const handleUpdateSelectedPatientContact = async (values: { phone?: string; address?: string }) => {
    if (!selectedReg) return;
    try {
      await apiFetch(`/api/v1/patients/${selectedReg.patientId}`, {
        method: 'PUT',
        body: JSON.stringify({
          phone: values.phone ?? '',
          address: values.address ?? '',
        }),
      });
      message.success('患者联系方式与住址已更新');
      setEditPatOpen(false);
      await loadWaitlist(selectedReg.id);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '更新失败');
    }
  };

  const handleRefreshDetailYb1101 = async () => {
    if (!selectedReg?.idCardNo) {
      message.warning('该患者未登记身份证号，无法查询医保 1101');
      return;
    }
    setDetailYbLoading(true);
    try {
      const res = await apiFetch<{
        msgId: string;
        baseinfo?: Yb1101BaseInfo | null;
        insuinfo?: Yb1101InsuInfo[];
        idetinfo?: Yb1101IdetInfo[];
        rawOutput?: unknown;
      }>('/api/v1/integration/yb/read-card', {
        method: 'POST',
        body: JSON.stringify({
          requestId: crypto.randomUUID(),
          patientId: selectedReg.patientId,
          mdtrtCertType: '02',
          mdtrtCertNo: selectedReg.idCardNo,
          psnName: selectedReg.patientName,
        }),
      });
      setDetailYbSnapshot({
        msgId: res.msgId || '',
        baseinfo: res.baseinfo ?? null,
        insuinfo: res.insuinfo ?? [],
        idetinfo: res.idetinfo ?? [],
        rawOutput: res.rawOutput,
      });
      message.success('已刷新该患者的医保 1101 全量信息');
      await loadWaitlist(selectedReg.id);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '查询医保 1101 失败');
    } finally {
      setDetailYbLoading(false);
    }
  };

  const ybRegCount = waitlist.filter((r) => r.feeType?.startsWith('YB_') && r.regStatus === 'REGISTERED').length;
  const activeRegCount = waitlist.filter((r) => r.regStatus === 'REGISTERED').length;

  return (
    <Space direction="vertical" size={12} style={{ width: '100%' }}>
      {/* 顶部操作栏：读身份证 / 读社保卡 / 扫医保码 / 无卡自费挂号 */}
      <Card
        size="small"
        style={{ background: '#f0f7ff', borderColor: '#bae0ff' }}
        styles={{ body: { padding: '10px 14px' } }}
      >
        <Space wrap size={8} style={{ width: '100%', justifyContent: 'space-between' }}>
          <Space wrap size={8}>
            <Button type="primary" icon={<IdcardOutlined />} onClick={() => openCardModal('ID_CARD')}>
              读身份证
            </Button>
            <Button
              type="primary"
              style={{ background: '#08979c', borderColor: '#08979c' }}
              icon={<CreditCardOutlined />}
              onClick={() => openCardModal('YB_CARD')}
            >
              读社保卡
            </Button>
            <Button icon={<QrcodeOutlined />} onClick={() => openCardModal('EC_CODE')}>
              扫医保码
            </Button>
            <Button
              icon={<PlusOutlined />}
              onClick={() => {
                selfPayForm.setFieldsValue({
                  gender: 'M',
                  deptId: clinicalDepts[0]?.id,
                  regTypePreset: 'NORMAL_0',
                  visitType: 'NORMAL',
                  regFee: 0,
                });
                setSelfPayOpen(true);
              }}
            >
              无卡自费挂号
            </Button>
          </Space>

          <Space size={8}>
            <Tag color="blue" style={{ margin: 0 }}>
              当日有效挂号 {activeRegCount} 人（医保 {ybRegCount} 人）
            </Tag>
            <Button size="small" icon={<ReloadOutlined />} onClick={() => void loadWaitlist(selectedRegId)}>
              刷新列表
            </Button>
          </Space>
        </Space>
      </Card>

      {/* 左右分栏主体：左侧当日挂号患者，右侧选中患者挂号详情 */}
      <Row gutter={12} align="top">
        {/* 左侧：当日挂号的患者列表 */}
        <Col xs={24} lg={10}>
          <Card
            size="small"
            title={`当日挂号患者（${filteredWaitlist.length}）`}
            extra={
              <Input
                allowClear
                size="small"
                style={{ width: 195 }}
                prefix={<SearchOutlined />}
                placeholder="姓名 / 流水号 / 科室"
                value={listFilter}
                onChange={(e) => setListFilter(e.target.value)}
              />
            }
            styles={{ body: { padding: 8 } }}
          >
            <Table
              size="small"
              rowKey="id"
              pagination={false}
              scroll={{ y: 560 }}
              dataSource={filteredWaitlist}
              locale={{ emptyText: '当日暂无挂号患者，请点击上方「读身份证 / 读社保卡」挂号' }}
              onRow={(record) => ({
                onClick: () => setSelectedRegId(record.id),
                style: {
                  cursor: 'pointer',
                  background: selectedRegId === record.id ? '#e6f4ff' : undefined,
                },
              })}
              columns={[
                {
                  title: '患者 / 挂号时间',
                  width: 155,
                  render: (_, r) => {
                    const age = calcAge(r.birthDate);
                    return (
                      <div>
                        <div>
                          <Text strong>{r.patientName}</Text>{' '}
                          <Text type="secondary" style={{ fontSize: 12 }}>
                            {formatGend(r.gender)}
                            {age ? `/${age}` : ''}
                          </Text>
                        </div>
                        <Text type="secondary" style={{ fontSize: 11 }}>
                          {formatTimeShort(r.createdAt)} · {r.regNo}
                        </Text>
                      </div>
                    );
                  },
                },
                {
                  title: '科室 / 医生',
                  width: 105,
                  render: (_, r) => (
                    <div>
                      <div>{r.deptName}</div>
                      <Text type="secondary" style={{ fontSize: 12 }}>
                        {r.doctorName || '未指定医生'}
                      </Text>
                    </div>
                  ),
                },
                {
                  title: '费别 / 状态',
                  width: 115,
                  render: (_, r) => (
                    <Space direction="vertical" size={2}>
                      <Tag color={r.feeType?.startsWith('YB_') ? 'green' : 'default'} style={{ margin: 0 }}>
                        {r.feeType === 'YB_LOCAL' ? '本地医保' : r.feeType === 'YB_REMOTE' ? '异地医保' : '自费'}
                      </Tag>
                      <Space size={4}>
                        <Tag color={r.regStatus === 'REGISTERED' ? 'blue' : 'default'} style={{ margin: 0, fontSize: 11 }}>
                          {r.regStatus === 'REGISTERED' ? '已挂号' : '已退号'}
                        </Tag>
                        <Tag
                          color={r.consultStatus === 'WAITING' ? 'orange' : r.consultStatus === 'IN_CONSULTATION' ? 'cyan' : 'green'}
                          style={{ margin: 0, fontSize: 11 }}
                        >
                          {r.consultStatus === 'WAITING' ? '待诊' : r.consultStatus === 'IN_CONSULTATION' ? '诊中' : '完诊'}
                        </Tag>
                      </Space>
                    </Space>
                  ),
                },
              ]}
            />
          </Card>
        </Col>

        {/* 右侧：点击左侧患者后显示其挂号信息与全量医保信息 */}
        <Col xs={24} lg={14}>
          <Card
            size="small"
            title={
              selectedReg ? (
                <Space size={8} wrap>
                  <span>患者挂号信息</span>
                  <Tag color="blue">{`${selectedReg.patientName}（${selectedReg.mrn}）`}</Tag>
                  <Tag color={selectedReg.regStatus === 'REGISTERED' ? 'green' : 'default'}>
                    {selectedReg.regStatus === 'REGISTERED' ? '已挂号' : '已退号'}
                  </Tag>
                  <Tag
                    color={
                      selectedReg.consultStatus === 'WAITING'
                        ? 'orange'
                        : selectedReg.consultStatus === 'IN_CONSULTATION'
                          ? 'blue'
                          : 'green'
                    }
                  >
                    {selectedReg.consultStatus === 'WAITING'
                      ? '待接诊'
                      : selectedReg.consultStatus === 'IN_CONSULTATION'
                        ? '接诊中'
                        : '已完诊'}
                  </Tag>
                </Space>
              ) : (
                '患者挂号信息'
              )
            }
            extra={
              selectedReg && (
                <Space size={6}>
                  <Button
                    size="small"
                    icon={<EditOutlined />}
                    onClick={() => {
                      editPatForm.setFieldsValue({
                        phone: selectedReg.phone ?? '',
                        address: selectedReg.address ?? '',
                      });
                      setEditPatOpen(true);
                    }}
                  >
                    补录电话/住址
                  </Button>
                  {selectedReg.idCardNo && (
                    <Button
                      size="small"
                      icon={<CreditCardOutlined />}
                      loading={detailYbLoading}
                      onClick={() => void handleRefreshDetailYb1101()}
                    >
                      刷新医保 1101
                    </Button>
                  )}
                  {selectedReg.allowedActions.includes('CANCEL') ? (
                    <Button
                      size="small"
                      type="primary"
                      ghost
                      icon={<SwapOutlined />}
                      onClick={() => {
                        reassignForm.setFieldsValue({
                          deptId: selectedReg.deptId,
                          doctorStaffId: selectedReg.doctorStaffId ?? undefined,
                          reason: '挂号窗口调整接诊医生',
                        });
                        setReassignOpen(true);
                      }}
                    >
                      换医生 / 改挂
                    </Button>
                  ) : (
                    <Tooltip title={selectedReg.disabledReasons.CANCEL || '当前状态不可修改医生/改挂'}>
                      <Button size="small" icon={<SwapOutlined />} disabled>
                        换医生 / 改挂
                      </Button>
                    </Tooltip>
                  )}
                  {selectedReg.allowedActions.includes('CANCEL') ? (
                    <Popconfirm title="确认退号作废？" onConfirm={() => void handleCancelReg(selectedReg)}>
                      <Button size="small" danger>
                        退号作废
                      </Button>
                    </Popconfirm>
                  ) : (
                    <Tooltip title={selectedReg.disabledReasons.CANCEL || '当前状态不可退号'}>
                      <Button size="small" disabled>
                        退号作废
                      </Button>
                    </Tooltip>
                  )}
                </Space>
              )
            }
          >
            {!selectedReg ? (
              <Empty description="点击左侧当日挂号患者，查看详细挂号与医保信息" style={{ padding: '80px 0' }} />
            ) : (
              <Space direction="vertical" size={12} style={{ width: '100%' }}>
                {/* ① 本次挂号详情 */}
                <Descriptions
                  size="small"
                  bordered
                  column={{ xs: 1, sm: 2, md: 3 }}
                  title={<Text strong style={{ fontSize: 13 }}>① 本次挂号信息</Text>}
                >
                  <Descriptions.Item label="门诊流水号">{selectedReg.regNo}</Descriptions.Item>
                  <Descriptions.Item label="挂号时间">{formatTimeShort(selectedReg.createdAt)}</Descriptions.Item>
                  <Descriptions.Item label="挂号科室">{selectedReg.deptName}</Descriptions.Item>
                  <Descriptions.Item label="接诊医生">{selectedReg.doctorName || '-'}</Descriptions.Item>
                  <Descriptions.Item label="号别">{VISIT_TYPE_MAP[selectedReg.visitType] || selectedReg.visitType}</Descriptions.Item>
                  <Descriptions.Item label="挂号费">¥{Number(selectedReg.regFee).toFixed(2)}</Descriptions.Item>
                  <Descriptions.Item label="费别">
                    <Tag color={selectedReg.feeType?.startsWith('YB_') ? 'green' : 'default'}>
                      {selectedReg.feeType === 'YB_LOCAL' ? '本地医保' : selectedReg.feeType === 'YB_REMOTE' ? '异地医保' : '自费'}
                    </Tag>
                  </Descriptions.Item>
                  <Descriptions.Item label="医保医疗类别">
                    {selectedReg.ybMedType ? `${MED_TYPE_MAP[selectedReg.ybMedType] || selectedReg.ybMedType} (${selectedReg.ybMedType})` : '-'}
                  </Descriptions.Item>
                  <Descriptions.Item label="医保就诊ID">{selectedReg.ybMdtrtId || '-'}</Descriptions.Item>
                  <Descriptions.Item label="参保险种">{formatInsutype(selectedReg.ybInsutype)}</Descriptions.Item>
                  <Descriptions.Item label="参保地医保区划">{selectedReg.ybInsuplcAdmdvs || '-'}</Descriptions.Item>
                  <Descriptions.Item label="临床诊断">{selectedReg.primaryDiagName || '-'}</Descriptions.Item>
                </Descriptions>

                {/* ② 患者与医保基本信息 */}
                <Descriptions
                  size="small"
                  bordered
                  column={{ xs: 1, sm: 2, md: 3 }}
                  title={<Text strong style={{ fontSize: 13 }}>② 患者与医保身份信息</Text>}
                >
                  <Descriptions.Item label="姓名">{detailYbSnapshot?.baseinfo?.psnName || selectedReg.patientName}</Descriptions.Item>
                  <Descriptions.Item label="性别">{formatGend(detailYbSnapshot?.baseinfo?.gend || selectedReg.gender)}</Descriptions.Item>
                  <Descriptions.Item label="出生日期 / 年龄">
                    {detailYbSnapshot?.baseinfo?.brdy || formatDateOnly(selectedReg.birthDate)}
                    {detailYbSnapshot?.baseinfo?.age
                      ? ` (${detailYbSnapshot.baseinfo.age}岁)`
                      : calcAge(selectedReg.birthDate)
                        ? ` (${calcAge(selectedReg.birthDate)})`
                        : ''}
                  </Descriptions.Item>
                  <Descriptions.Item label="身份证号">{detailYbSnapshot?.baseinfo?.certno || selectedReg.idCardNo || '-'}</Descriptions.Item>
                  <Descriptions.Item label="人员编号 (psn_no)">{detailYbSnapshot?.baseinfo?.psnNo || selectedReg.ybPsnNo || '-'}</Descriptions.Item>
                  <Descriptions.Item label="民族">{formatNaty(detailYbSnapshot?.baseinfo?.naty)}</Descriptions.Item>
                  <Descriptions.Item label="联系电话">{selectedReg.phone || '-'}</Descriptions.Item>
                  <Descriptions.Item label="现住址" span={2}>
                    {selectedReg.address || '-'}
                  </Descriptions.Item>
                </Descriptions>

                {/* ③ 该患者最近一次 1101 全量医保参保明细 */}
                <Spin spinning={detailYbLoading}>
                  <div>
                    <div style={{ marginBottom: 6, display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                      <Text strong style={{ fontSize: 13 }}>
                        ③ 医保 1101 参保与特殊身份明细
                        {detailYbSnapshot ? `（参保 ${detailYbSnapshot.insuinfo.length} 条 / 特殊身份 ${detailYbSnapshot.idetinfo.length} 条）` : ''}
                      </Text>
                      {detailYbSnapshot && (
                        <Button size="small" icon={<CodeOutlined />} onClick={() => setDetailShowRaw((p) => !p)}>
                          {detailShowRaw ? '隐藏原始报文' : '原始 1101 报文'}
                        </Button>
                      )}
                    </div>
                    <Table
                      size="small"
                      bordered
                      pagination={false}
                      scroll={{ x: 860 }}
                      locale={{ emptyText: '该患者暂无本地医保 1101 查询快照（可点右上角「刷新医保 1101」获取）' }}
                      rowKey={(_, idx) => String(idx)}
                      dataSource={detailYbSnapshot?.insuinfo ?? []}
                      columns={[
                        { title: '险种', dataIndex: 'insutype', width: 175, render: (v) => formatInsutype(v) },
                        {
                          title: '参保状态',
                          dataIndex: 'psnInsuStas',
                          width: 95,
                          render: (v: string | null) => {
                            const info = v ? PSN_INSU_STAS_MAP[v] : undefined;
                            return info ? <Tag color={info.color}>{`${info.label} (${v})`}</Tag> : v || '-';
                          },
                        },
                        {
                          title: '个账余额',
                          dataIndex: 'balc',
                          width: 95,
                          align: 'right',
                          render: (v: number) => <strong style={{ color: Number(v) > 0 ? '#1677ff' : undefined }}>¥{Number(v ?? 0).toFixed(2)}</strong>,
                        },
                        { title: '人员类别', dataIndex: 'psnType', width: 115, render: (v) => formatPsnType(v) },
                        { title: '参保区划', dataIndex: 'insuplcAdmdvs', width: 100, render: (v) => v || '-' },
                        { title: '公务员', dataIndex: 'cvlservFlag', width: 70, render: (v) => (v === '1' ? '是' : v === '0' ? '否' : v || '-') },
                        { title: '单位名称', dataIndex: 'empName', width: 170, ellipsis: true, render: (v) => v || '-' },
                        { title: '参保日期', dataIndex: 'psnInsuDate', width: 100, render: (v) => v || '-' },
                      ]}
                    />

                    {detailYbSnapshot && detailYbSnapshot.idetinfo.length > 0 && (
                      <Table
                        size="small"
                        bordered
                        pagination={false}
                        style={{ marginTop: 8 }}
                        rowKey={(_, idx) => String(idx)}
                        dataSource={detailYbSnapshot.idetinfo}
                        columns={[
                          { title: '特殊身份类别', dataIndex: 'psnIdetType', render: (v) => <Tag color="gold">{v || '-'}</Tag> },
                          { title: '等级', dataIndex: 'psnTypeLv', render: (v) => v || '-' },
                          { title: '开始时间', dataIndex: 'begntime', render: (v) => v || '-' },
                          { title: '结束时间', dataIndex: 'endtime', render: (v) => v || '-' },
                          { title: '备注', dataIndex: 'memo', render: (v) => v || '-' },
                        ]}
                      />
                    )}

                    {detailShowRaw && detailYbSnapshot && (
                      <pre
                        style={{
                          margin: '8px 0 0',
                          padding: 10,
                          background: '#fafafa',
                          border: '1px solid #f0f0f0',
                          borderRadius: 6,
                          maxHeight: 220,
                          overflow: 'auto',
                          fontSize: 12,
                        }}
                      >
                        {JSON.stringify(detailYbSnapshot.rawOutput ?? detailYbSnapshot, null, 2)}
                      </pre>
                    )}
                  </div>
                </Spin>
              </Space>
            )}
          </Card>
        </Col>
      </Row>

      {/* 刷卡 / 读身份证 / 读社保卡 / 扫医保码 挂号弹窗 */}
      <Modal
        open={cardModalOpen}
        width={980}
        destroyOnClose={false}
        title={
          <Space size={8}>
            {cardModalMode === 'ID_CARD' ? (
              <IdcardOutlined style={{ color: '#1677ff' }} />
            ) : cardModalMode === 'YB_CARD' ? (
              <CreditCardOutlined style={{ color: '#08979c' }} />
            ) : (
              <QrcodeOutlined style={{ color: '#1677ff' }} />
            )}
            <span>
              {cardModalMode === 'ID_CARD'
                ? '读身份证 · 门诊挂号'
                : cardModalMode === 'YB_CARD'
                  ? '读社保卡 · 门诊挂号'
                  : '扫医保电子凭证 · 门诊挂号'}
            </span>
            {modalCardData?.msgId && (
              <Text type="secondary" style={{ fontSize: 12, fontWeight: 400 }}>
                1101 流水号：{modalCardData.msgId}
              </Text>
            )}
          </Space>
        }
        onCancel={() => setCardModalOpen(false)}
        footer={[
          <Button key="cancel" onClick={() => setCardModalOpen(false)}>
            取消
          </Button>,
          <Button
            key="submit"
            type="primary"
            loading={submittingReg}
            disabled={!modalPatient}
            onClick={() => regForm.submit()}
          >
            {currentFeeType?.startsWith('YB_') ? '确认医保挂号（2201 登记）' : '确认挂号'}
          </Button>,
        ]}
      >
        <Spin spinning={cardReading} tip="正在读卡并查询医保 1101 全量信息...">
          <Space direction="vertical" size={12} style={{ width: '100%' }}>
            {/* 弹窗顶部：设备重读按钮 + 手输/扫码兜底区 */}
            <Card size="small" style={{ background: '#f5faff', borderColor: '#bae0ff' }} styles={{ body: { padding: '8px 12px' } }}>
              <Space wrap size={8} style={{ width: '100%', justifyContent: 'space-between' }}>
                <Space wrap size={8}>
                  {cardModalMode === 'ID_CARD' && (
                    <Button
                      type="primary"
                      icon={<IdcardOutlined />}
                      onClick={() => void triggerHardwareReadInModal('ID_CARD')}
                    >
                      重新读身份证
                    </Button>
                  )}
                  {cardModalMode === 'YB_CARD' && (
                    <Button
                      type="primary"
                      style={{ background: '#08979c', borderColor: '#08979c' }}
                      icon={<CreditCardOutlined />}
                      onClick={() => void triggerHardwareReadInModal('YB_CARD')}
                    >
                      重新读社保卡
                    </Button>
                  )}

                  {cardModalMode !== 'EC_CODE' && (
                    <Input
                      allowClear
                      style={{ width: 120 }}
                      placeholder="姓名(手输必填)"
                      value={modalManualName}
                      onChange={(e) => setModalManualName(e.target.value)}
                      onPressEnter={() => void handleModalManualQuery()}
                    />
                  )}
                  <Input
                    ref={modalInputRef}
                    allowClear
                    style={{ width: 240 }}
                    placeholder={cardModalMode === 'EC_CODE' ? '扫码枪扫描医保电子凭证回车' : '无读卡器时输入身份证号回车'}
                    value={modalManualNo}
                    onChange={(e) => setModalManualNo(e.target.value)}
                    onPressEnter={() => void handleModalManualQuery()}
                  />
                  <Button icon={<SearchOutlined />} onClick={() => void handleModalManualQuery()}>
                    查询医保 (1101)
                  </Button>
                </Space>

                {modalCardData && (
                  <Button size="small" icon={<CodeOutlined />} onClick={() => setModalShowRaw((p) => !p)}>
                    {modalShowRaw ? '隐藏原始报文' : '查看原始 1101 报文'}
                  </Button>
                )}
              </Space>
            </Card>

            {cardStatusAlert && (
              <Alert type={cardStatusAlert.type} showIcon message={cardStatusAlert.text} />
            )}

            {/* 弹窗 ①：刷卡获取的人员基本信息 (baseinfo) */}
            <Descriptions
              size="small"
              bordered
              column={{ xs: 2, sm: 3, md: 4 }}
              title={<Text strong style={{ fontSize: 13 }}>① 刷卡/医保 1101 人员基本信息（baseinfo）</Text>}
            >
              <Descriptions.Item label="姓名">{modalCardData?.baseinfo?.psnName || modalPatient?.name || '-'}</Descriptions.Item>
              <Descriptions.Item label="病历号">{modalPatient?.mrn || '-'}</Descriptions.Item>
              <Descriptions.Item label="性别">{formatGend(modalCardData?.baseinfo?.gend || modalPatient?.gender)}</Descriptions.Item>
              <Descriptions.Item label="年龄">
                {modalCardData?.baseinfo?.age ? `${modalCardData.baseinfo.age} 岁` : calcAge(modalPatient?.birthDate) || '-'}
              </Descriptions.Item>
              <Descriptions.Item label="出生日期 (brdy)">{modalCardData?.baseinfo?.brdy || formatDateOnly(modalPatient?.birthDate)}</Descriptions.Item>
              <Descriptions.Item label="民族 (naty)">{formatNaty(modalCardData?.baseinfo?.naty)}</Descriptions.Item>
              <Descriptions.Item label="证件类型">{formatCertType(modalCardData?.baseinfo?.psnCertType)}</Descriptions.Item>
              <Descriptions.Item label="证件号码">{modalCardData?.baseinfo?.certno || modalCardData?.certNo || modalPatient?.idCardNo || '-'}</Descriptions.Item>
              <Descriptions.Item label="人员编号 (psn_no)">{modalCardData?.baseinfo?.psnNo || modalCardData?.psnNo || modalPatient?.ybPsnNo || '-'}</Descriptions.Item>
              <Descriptions.Item label="联系电话">{modalPatient?.phone || '-'}</Descriptions.Item>
              <Descriptions.Item label="现住址">{modalPatient?.address || modalCardData?.cardAddress || '-'}</Descriptions.Item>
              <Descriptions.Item label="扩展信息">{modalCardData?.baseinfo?.expContent || '-'}</Descriptions.Item>
            </Descriptions>

            {/* 弹窗 ②：刷卡获取的全部参保信息 (insuinfo) */}
            <div>
              <div style={{ marginBottom: 6, display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                <Text strong style={{ fontSize: 13 }}>
                  ② 医保参保信息（insuinfo，共 {modalCardData?.insuinfo.length ?? 0} 条 — 单选本次挂号使用险种）
                </Text>
                {activeModalInsu && (
                  <Text type="secondary" style={{ fontSize: 12 }}>
                    已选：{formatInsutype(activeModalInsu.insutype)} · 个账余额 ¥{Number(activeModalInsu.balc ?? 0).toFixed(2)}
                  </Text>
                )}
              </div>
              <Table
                size="small"
                bordered
                pagination={false}
                scroll={{ x: 900 }}
                locale={{ emptyText: '等待刷卡或查询医保 1101 后展示参保数据' }}
                rowKey={(_, idx) => String(idx)}
                dataSource={modalCardData?.insuinfo ?? []}
                rowSelection={
                  modalCardData && modalCardData.insuinfo.length > 0
                    ? {
                        type: 'radio',
                        selectedRowKeys: modalSelectedInsuIdx >= 0 ? [String(modalSelectedInsuIdx)] : [],
                        onChange: (keys) => {
                          const idx = Number(keys[0]);
                          if (!Number.isNaN(idx)) applyModalInsu(idx);
                        },
                      }
                    : undefined
                }
                onRow={(_, idx) => ({
                  onClick: () => {
                    if (typeof idx === 'number') applyModalInsu(idx);
                  },
                  style: { cursor: modalCardData ? 'pointer' : 'default' },
                })}
                columns={[
                  { title: '险种 (insutype)', dataIndex: 'insutype', width: 185, render: (v) => formatInsutype(v) },
                  {
                    title: '参保状态',
                    dataIndex: 'psnInsuStas',
                    width: 95,
                    render: (v: string | null) => {
                      const info = v ? PSN_INSU_STAS_MAP[v] : undefined;
                      return info ? <Tag color={info.color}>{`${info.label} (${v})`}</Tag> : v || '-';
                    },
                  },
                  {
                    title: '个账余额',
                    dataIndex: 'balc',
                    width: 100,
                    align: 'right',
                    render: (v: number) => <strong style={{ color: Number(v) > 0 ? '#1677ff' : undefined }}>¥{Number(v ?? 0).toFixed(2)}</strong>,
                  },
                  { title: '人员类别', dataIndex: 'psnType', width: 120, render: (v) => formatPsnType(v) },
                  {
                    title: '参保区划',
                    dataIndex: 'insuplcAdmdvs',
                    width: 125,
                    render: (v: string | null) => (
                      <Space size={4}>
                        <span>{v || '-'}</span>
                        {v && <Tag color={v.startsWith('1502') ? 'green' : 'purple'}>{v.startsWith('1502') ? '本地' : '异地'}</Tag>}
                      </Space>
                    ),
                  },
                  { title: '公务员', dataIndex: 'cvlservFlag', width: 70, render: (v) => (v === '1' ? '是' : v === '0' ? '否' : v || '-') },
                  { title: '单位名称', dataIndex: 'empName', width: 180, ellipsis: true, render: (v) => v || '-' },
                  { title: '参保日期', dataIndex: 'psnInsuDate', width: 100, render: (v) => v || '-' },
                  { title: '暂停日期', dataIndex: 'pausInsuDate', width: 100, render: (v) => v || '-' },
                ]}
              />
            </div>

            {/* 弹窗 ③：特殊身份信息 (idetinfo) */}
            {modalCardData && modalCardData.idetinfo.length > 0 && (
              <div>
                <Text strong style={{ fontSize: 13 }}>
                  ③ 特殊身份信息（idetinfo，{modalCardData.idetinfo.length} 条）
                </Text>
                <Table
                  size="small"
                  bordered
                  pagination={false}
                  style={{ marginTop: 6 }}
                  rowKey={(_, idx) => String(idx)}
                  dataSource={modalCardData.idetinfo}
                  columns={[
                    { title: '身份类别', dataIndex: 'psnIdetType', render: (v) => <Tag color="gold">{v || '-'}</Tag> },
                    { title: '等级', dataIndex: 'psnTypeLv', render: (v) => v || '-' },
                    { title: '开始时间', dataIndex: 'begntime', render: (v) => v || '-' },
                    { title: '结束时间', dataIndex: 'endtime', render: (v) => v || '-' },
                    { title: '备注', dataIndex: 'memo', render: (v) => v || '-' },
                  ]}
                />
              </div>
            )}

            {modalShowRaw && modalCardData && (
              <pre
                style={{
                  margin: 0,
                  padding: 10,
                  background: '#fafafa',
                  border: '1px solid #f0f0f0',
                  borderRadius: 6,
                  maxHeight: 200,
                  overflow: 'auto',
                  fontSize: 12,
                }}
              >
                {JSON.stringify(modalCardData.rawOutput ?? modalCardData, null, 2)}
              </pre>
            )}

            {/* 弹窗 ④：本次挂号登记表单 */}
            <div style={{ background: '#fafafa', padding: '12px 14px 2px', borderRadius: 6, border: '1px solid #f0f0f0' }}>
              <div style={{ marginBottom: 8 }}>
                <Text strong style={{ fontSize: 13 }}>本次挂号登记</Text>
              </div>
              {currentFeeType?.startsWith('YB_') && modalInsuPaused && (
                <Alert
                  type="warning"
                  showIcon
                  style={{ marginBottom: 10 }}
                  message="当前选中的参保险种处于非正常参保状态（暂停/终止），请核对或切换为正常参保险种。"
                />
              )}
              <Form
                form={regForm}
                layout="vertical"
                initialValues={{
                  deptId: clinicalDepts[0]?.id,
                  regTypePreset: 'NORMAL_0',
                  visitType: 'NORMAL',
                  feeType: 'YB_LOCAL',
                  ybMedType: '11',
                  regFee: 0,
                }}
                onFinish={handleConfirmModalRegister}
              >
                <Form.Item name="visitType" hidden>
                  <Input />
                </Form.Item>
                <Row gutter={10}>
                  <Col span={4}>
                    <Form.Item label="挂号科室" name="deptId" rules={[{ required: true }]}>
                      <Select options={clinicalDepts.map((d) => ({ value: d.id, label: d.name }))} />
                    </Form.Item>
                  </Col>
                  <Col span={5}>
                    <Form.Item label="接诊医生" name="doctorStaffId">
                      <Select
                        allowClear
                        showSearch
                        optionFilterProp="label"
                        placeholder="选医生（可空）"
                        options={modalDoctorOptions}
                      />
                    </Form.Item>
                  </Col>
                  <Col span={5}>
                    <Form.Item label="挂号类型 / 号别" name="regTypePreset">
                      <Select
                        options={REG_TYPE_PRESETS.map((p) => ({ value: p.key, label: p.label }))}
                        onChange={(key) => {
                          const preset = REG_TYPE_PRESETS.find((p) => p.key === key);
                          if (preset) {
                            regForm.setFieldsValue({ visitType: preset.visitType, regFee: preset.regFee });
                          }
                        }}
                      />
                    </Form.Item>
                  </Col>
                  <Col span={3}>
                    <Form.Item label="费别" name="feeType">
                      <Select
                        options={[
                          { value: 'YB_LOCAL', label: '本地医保' },
                          { value: 'YB_REMOTE', label: '异地医保' },
                          { value: 'SELF_PAY', label: '自费' },
                        ]}
                      />
                    </Form.Item>
                  </Col>
                  <Col span={4}>
                    <Form.Item label="医保医疗类别" name="ybMedType">
                      <Select
                        disabled={!currentFeeType?.startsWith('YB_')}
                        options={[
                          { value: '11', label: '11 - 普通门诊' },
                          { value: '9110', label: '9110 - 住院前门诊' },
                          { value: '14', label: '14 - 门诊慢特病' },
                          { value: '12', label: '12 - 门诊急诊' },
                          { value: '98', label: '98 - 账户共济' },
                        ]}
                      />
                    </Form.Item>
                  </Col>
                  <Col span={3}>
                    <Form.Item label="挂号费(元)" name="regFee">
                      <InputNumber min={0} step={1} precision={2} style={{ width: '100%' }} />
                    </Form.Item>
                  </Col>
                </Row>
              </Form>
            </div>
          </Space>
        </Spin>
      </Modal>

      {/* 无卡自费一步挂号弹窗（自动建档 + 挂号） */}
      <Modal
        open={selfPayOpen}
        width={640}
        title="无卡自费挂号（自动建档并挂号）"
        confirmLoading={selfPaySubmitting}
        onCancel={() => setSelfPayOpen(false)}
        onOk={() => selfPayForm.submit()}
      >
        <Form form={selfPayForm} layout="vertical" onFinish={handleSelfPayRegister}>
          <Form.Item name="visitType" hidden>
            <Input />
          </Form.Item>
          <Row gutter={10}>
            <Col span={12}>
              <Form.Item label="患者姓名" name="name" rules={[{ required: true, message: '请输入姓名' }]}>
                <Input />
              </Form.Item>
            </Col>
            <Col span={12}>
              <Form.Item label="性别" name="gender">
                <Select options={[{ value: 'M', label: '男' }, { value: 'F', label: '女' }]} />
              </Form.Item>
            </Col>
          </Row>
          <Row gutter={10}>
            <Col span={12}>
              <Form.Item label="身份证号（选填，已建档自动关联）" name="idCardNo">
                <Input />
              </Form.Item>
            </Col>
            <Col span={12}>
              <Form.Item label="联系电话" name="phone">
                <Input />
              </Form.Item>
            </Col>
          </Row>
          <Form.Item label="现住址" name="address">
            <Input />
          </Form.Item>
          <Row gutter={10}>
            <Col span={8}>
              <Form.Item label="挂号科室" name="deptId" rules={[{ required: true }]}>
                <Select options={clinicalDepts.map((d) => ({ value: d.id, label: d.name }))} />
              </Form.Item>
            </Col>
            <Col span={8}>
              <Form.Item label="接诊医生" name="doctorStaffId">
                <Select allowClear showSearch optionFilterProp="label" placeholder="可空" options={selfPayDoctorOptions} />
              </Form.Item>
            </Col>
            <Col span={8}>
              <Form.Item label="挂号类型" name="regTypePreset">
                <Select
                  options={REG_TYPE_PRESETS.map((p) => ({ value: p.key, label: p.label }))}
                  onChange={(key) => {
                    const preset = REG_TYPE_PRESETS.find((p) => p.key === key);
                    if (preset) {
                      selfPayForm.setFieldsValue({ visitType: preset.visitType, regFee: preset.regFee });
                    }
                  }}
                />
              </Form.Item>
            </Col>
          </Row>
          <Form.Item label="挂号费（元）" name="regFee">
            <InputNumber min={0} step={1} precision={2} style={{ width: 160 }} />
          </Form.Item>
        </Form>
      </Modal>

      {/* 换医生 / 改挂弹窗（医保自动 2202 撤销 + 2201 重挂） */}
      <Modal
        open={reassignOpen}
        width={520}
        title={`换医生 / 改挂：${selectedReg?.patientName ?? ''}（${selectedReg?.regNo ?? ''}）`}
        confirmLoading={reassignSubmitting}
        okText={selectedReg?.feeType?.startsWith('YB_') && selectedReg?.ybMdtrtId ? '确认医保改挂（2202+2201）' : '确认修改'}
        onCancel={() => setReassignOpen(false)}
        onOk={() => reassignForm.submit()}
      >
        <Space direction="vertical" size={12} style={{ width: '100%' }}>
          {selectedReg && (
            <Alert
              type={selectedReg.feeType?.startsWith('YB_') && selectedReg.ybMdtrtId ? 'info' : 'success'}
              showIcon
              message={
                selectedReg.feeType?.startsWith('YB_') && selectedReg.ybMdtrtId
                  ? `当前：${selectedReg.deptName} · ${selectedReg.doctorName || '未指定医生'}。确认后将自动执行「2202 撤销原医保号 → 2201 按新医生重挂」，保证医保平台医师信息与院内一致。`
                  : `当前：${selectedReg.deptName} · ${selectedReg.doctorName || '未指定医生'}。自费号将直接更新挂号科室与接诊医生。`
              }
            />
          )}
          <Form form={reassignForm} layout="vertical" onFinish={handleReassignSubmit}>
            <Form.Item label="新挂号科室" name="deptId" rules={[{ required: true, message: '请选择科室' }]}>
              <Select options={clinicalDepts.map((d) => ({ value: d.id, label: d.name }))} />
            </Form.Item>
            <Form.Item label="新接诊医生" name="doctorStaffId">
              <Select
                allowClear
                showSearch
                optionFilterProp="label"
                placeholder="请选择新接诊医生（可空）"
                options={reassignDoctorOptions}
              />
            </Form.Item>
            <Form.Item label="改挂原因" name="reason">
              <Input placeholder="例如：患者改看其他专家 / 窗口调整接诊医生" />
            </Form.Item>
          </Form>
        </Space>
      </Modal>

      {/* 补录电话/住址弹窗 */}
      <Modal
        open={editPatOpen}
        title={`补录患者联系方式：${selectedReg?.patientName ?? ''}`}
        onCancel={() => setEditPatOpen(false)}
        onOk={() => editPatForm.submit()}
      >
        <Form form={editPatForm} layout="vertical" onFinish={handleUpdateSelectedPatientContact}>
          <Form.Item label="联系电话" name="phone">
            <Input placeholder="请输入手机号或固定电话" />
          </Form.Item>
          <Form.Item label="现住址" name="address">
            <Input placeholder="请输入现住址" />
          </Form.Item>
        </Form>
      </Modal>
    </Space>
  );
}
