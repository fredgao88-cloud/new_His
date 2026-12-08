/**
 * 新 HIS 临床单据标准打印引擎（Word 风格实时预览 + 隐藏 iframe 精准出纸）
 * 所有业务页直接调用 printPrescription / printAdmissionNotice / printInpatientDailyFee / printEmrDocument
 * 即可自动唤起全局 ClinicalPrintModal 预览设置弹窗。
 */

export type PaperSize = 'A4' | 'A5' | 'B5';

export interface PrintJobPayload {
  docKey: 'RX' | 'NOTICE' | 'DAILY_FEE' | 'EMR';
  docTitle: string;
  defaultPageSize: PaperSize;
  headerHtml: string;
  bodyHtml: string;
  footerHtml: string;
}

type PrintHandler = (job: PrintJobPayload) => void;
let activePrintHandler: PrintHandler | null = null;

export function registerPrintModalHandler(handler: PrintHandler | null): void {
  activePrintHandler = handler;
}

function dispatchPrintJob(job: PrintJobPayload): void {
  if (activePrintHandler) {
    activePrintHandler(job);
  } else {
    console.warn('ClinicalPrintModal is not mounted yet.');
  }
}

const HOSPITAL_TITLE = '医院临床诊疗单据（新 HIS）';

export function printPrescription(params: {
  rxNo: string;
  rxType: string;
  patientName: string;
  mrn: string;
  deptName: string;
  regNo: string;
  diagName?: string | null;
  totalAmount: number;
  herbalDoses?: number | null;
  decoctionMethod?: string | null;
  createdAt?: string;
}): void {
  const typeLabel =
    params.rxType === 'HERBAL'
      ? '中药饮片处方笺'
      : params.rxType === 'WESTERN'
        ? '西药/中成药处方笺'
        : '门诊检验检查/治疗申请单';

  const herbalLine =
    params.rxType === 'HERBAL'
      ? `<div class="section"><span class="section-label">中药剂法：</span>共 ${params.herbalDoses ?? 7} 剂 · ${params.decoctionMethod === 'HOSPITAL_DECOCT' ? '医院代煎' : '患者自煎'}</div>`
      : '';

  dispatchPrintJob({
    docKey: 'RX',
    docTitle: `${typeLabel}-${params.rxNo}`,
    defaultPageSize: 'A5',
    headerHtml: `
      <div class="header">
        <h1>${HOSPITAL_TITLE}</h1>
        <h2>${typeLabel}</h2>
      </div>`,
    bodyHtml: `
      <div class="meta-grid">
        <div><strong>姓名：</strong>${params.patientName}</div>
        <div><strong>病历号：</strong>${params.mrn}</div>
        <div><strong>门诊号：</strong>${params.regNo}</div>
        <div><strong>科室：</strong>${params.deptName}</div>
        <div><strong>处方号：</strong>${params.rxNo}</div>
        <div><strong>开立时间：</strong>${(params.createdAt || new Date().toISOString()).replace('T', ' ').slice(0, 16)}</div>
      </div>
      <div class="section"><span class="section-label">临床诊断：</span>${params.diagName || '详见门诊病历'}</div>
      ${herbalLine}
      <div class="rp-mark">Rp:</div>
      <div class="section" style="min-height: 120px; border: 1px solid #d1d5db; padding: 12px; border-radius: 4px;">
        <div>处方单号：<strong>${params.rxNo}</strong>（药品与收费明细以院内系统核销为准）</div>
        <div style="margin-top: 10px; font-size: 1.1em;"><strong>合计金额：¥${Number(params.totalAmount).toFixed(2)}</strong></div>
      </div>`,
    footerHtml: `
      <div class="footer-sign">
        <span>医师签名：__________</span>
        <span>审核/调配：__________</span>
        <span>核对/发药：__________</span>
      </div>`,
  });
}

export function printAdmissionNotice(params: {
  noticeNo: string;
  patientName: string;
  mrn: string;
  targetDeptName: string;
  targetWardName: string;
  admitDiagName: string;
  prepaySuggest: number;
}): void {
  dispatchPrintJob({
    docKey: 'NOTICE',
    docTitle: `入院通知单-${params.noticeNo}`,
    defaultPageSize: 'A5',
    headerHtml: `
      <div class="header">
        <h1>${HOSPITAL_TITLE}</h1>
        <h2>入院通知单（住院证）</h2>
      </div>`,
    bodyHtml: `
      <div class="meta-grid">
        <div><strong>住院证号：</strong>${params.noticeNo}</div>
        <div><strong>患者姓名：</strong>${params.patientName}</div>
        <div><strong>病历号：</strong>${params.mrn}</div>
        <div><strong>拟入科室：</strong>${params.targetDeptName}</div>
        <div><strong>拟入病区：</strong>${params.targetWardName}</div>
        <div><strong>开证日期：</strong>${new Date().toISOString().slice(0, 10)}</div>
      </div>
      <table>
        <tr><th style="width: 130px;">入院初步诊断</th><td>${params.admitDiagName}</td></tr>
        <tr><th>建议预交金</th><td><strong>¥${Number(params.prepaySuggest).toFixed(2)}</strong></td></tr>
        <tr><th>办理须知</th><td>请携带身份证、医保卡/电子凭证及本通知单前往一楼收费室办理入院登记与预交金缴纳，再到病区护士站分床入区。</td></tr>
      </table>`,
    footerHtml: `
      <div class="footer-sign">
        <span>门诊医师签名：__________</span>
        <span>住院处经办：__________</span>
        <span>打印时间：${new Date().toLocaleString('zh-CN')}</span>
      </div>`,
  });
}

export function printInpatientDailyFee(params: {
  admNo: string;
  patientName: string;
  mrn: string;
  wardName: string;
  bedNo: string | null;
  depositBalance: number;
  totalFee: number;
  items: Array<{
    chargeDate: string;
    itemName: string;
    mrFeeCategory: string;
    quantity: number;
    unitPrice: number;
    amount: number;
  }>;
}): void {
  const rowsHtml = params.items
    .map(
      (it) => `<tr>
        <td>${(it.chargeDate || '').slice(0, 10)}</td>
        <td>${it.itemName}</td>
        <td>${it.mrFeeCategory}</td>
        <td class="num">${Number(it.quantity).toFixed(2)}</td>
        <td class="num">¥${Number(it.unitPrice).toFixed(2)}</td>
        <td class="num">¥${Number(it.amount).toFixed(2)}</td>
      </tr>`,
    )
    .join('');

  dispatchPrintJob({
    docKey: 'DAILY_FEE',
    docTitle: `住院费用清单-${params.admNo}`,
    defaultPageSize: 'A4',
    headerHtml: `
      <div class="header">
        <h1>${HOSPITAL_TITLE}</h1>
        <h2>住院患者费用一日清单与总费用汇总</h2>
      </div>`,
    bodyHtml: `
      <div class="meta-grid">
        <div><strong>住院号：</strong>${params.admNo}</div>
        <div><strong>姓名：</strong>${params.patientName}</div>
        <div><strong>病历号：</strong>${params.mrn}</div>
        <div><strong>病区/床号：</strong>${params.wardName} / ${params.bedNo || '未分床'}</div>
        <div><strong>预交金余额：</strong>¥${Number(params.depositBalance).toFixed(2)}</div>
        <div><strong>累计总费用：</strong><strong>¥${Number(params.totalFee).toFixed(2)}</strong></div>
      </div>
      <table>
        <thead>
          <tr>
            <th style="width: 95px;">发生日期</th>
            <th>费用项目名称</th>
            <th style="width: 120px;">病案费用分类</th>
            <th class="num" style="width: 70px;">数量</th>
            <th class="num" style="width: 85px;">单价</th>
            <th class="num" style="width: 90px;">金额</th>
          </tr>
        </thead>
        <tbody>${rowsHtml || '<tr><td colspan="6" style="text-align:center;">暂无费用明细</td></tr>'}</tbody>
      </table>`,
    footerHtml: `
      <div class="footer-sign">
        <span>核对人：__________</span>
        <span>患者/家属签字：__________</span>
        <span>打印时间：${new Date().toLocaleString('zh-CN')}</span>
      </div>`,
  });
}

export function printEmrDocument(params: {
  title: string;
  patientName: string;
  mrn: string;
  visitNo: string;
  status: string;
  content: Record<string, unknown>;
}): void {
  const fieldLabels: Record<string, string> = {
    chiefComplaint: '主诉 / 病例特点',
    presentIllness: '现病史',
    physicalExam: '体格检查',
    tcmFourDiag: '中医四诊',
    tcmDiagBasis: '中医辨病辨证依据',
    westDiagBasis: '西医诊断依据',
    primaryDiagName: '初步诊断',
    primaryDiagCode: '诊断编码',
    treatmentPlan: '诊疗计划 / 经过 / 医嘱',
  };

  const rows = Object.entries(params.content)
    .filter(([, v]) => v !== null && v !== undefined && v !== '' && typeof v !== 'object')
    .map(
      ([k, v]) => `<div class="section"><span class="section-label">${fieldLabels[k] || k}：</span>${String(v)}</div>`,
    )
    .join('');

  dispatchPrintJob({
    docKey: 'EMR',
    docTitle: `${params.title}-${params.patientName}`,
    defaultPageSize: 'A4',
    headerHtml: `
      <div class="header">
        <h1>${HOSPITAL_TITLE}</h1>
        <h2>${params.title}</h2>
      </div>`,
    bodyHtml: `
      <div class="meta-grid">
        <div><strong>姓名：</strong>${params.patientName}</div>
        <div><strong>病历号：</strong>${params.mrn}</div>
        <div><strong>就诊/住院号：</strong>${params.visitNo}</div>
        <div><strong>文书状态：</strong>${params.status}</div>
        <div><strong>打印时间：</strong>${new Date().toLocaleString('zh-CN')}</div>
      </div>
      <div style="min-height: 260px;">${rows || '<p>（空白文书）</p>'}</div>`,
    footerHtml: `
      <div class="footer-sign">
        <span>书写医师签名：__________</span>
        <span>上级医师查房签名：__________</span>
      </div>`,
  });
}
