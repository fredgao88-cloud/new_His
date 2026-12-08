import { useEffect, useMemo, useState } from 'react';
import {
  Button,
  Divider,
  InputNumber,
  Modal,
  Radio,
  Select,
  Space,
  Switch,
  Typography,
  message,
} from 'antd';
import { PrinterOutlined } from '@ant-design/icons';
import { PaperSize, PrintJobPayload, registerPrintModalHandler } from '../utils/clinicalPrint';

const { Text } = Typography;

interface PrintSettings {
  paperSize: PaperSize;
  orientation: 'portrait' | 'landscape';
  marginMm: number;
  copies: number;
  fontSizePx: number;
  zoomPct: number;
  showHeader: boolean;
  showFooter: boolean;
}

const PAPER_MM: Record<PaperSize, { w: number; h: number }> = {
  A4: { w: 210, h: 297 },
  A5: { w: 148, h: 210 },
  B5: { w: 176, h: 250 },
};

const PREF_PREFIX = 'newhis_print_pref_';

function loadSavedSettings(docKey: string, defaultPageSize: PaperSize): PrintSettings {
  try {
    const raw = localStorage.getItem(`${PREF_PREFIX}${docKey}`);
    if (raw) {
      return JSON.parse(raw) as PrintSettings;
    }
  } catch {
    // ignore corrupted storage
  }
  return {
    paperSize: defaultPageSize,
    orientation: 'portrait',
    marginMm: 12,
    copies: 1,
    fontSizePx: 13,
    zoomPct: 100,
    showHeader: true,
    showFooter: true,
  };
}

function buildClinicalStyles(settings: PrintSettings): string {
  return `
    @page { size: ${settings.paperSize} ${settings.orientation}; margin: ${settings.marginMm}mm; }
    * { box-sizing: border-box; }
    body {
      font-family: "SimSun", "Songti SC", "Microsoft YaHei", serif;
      color: #111827;
      font-size: ${settings.fontSizePx}px;
      line-height: 1.6;
      margin: 0;
      padding: 0;
    }
    .his-page-copy { page-break-after: always; }
    .his-page-copy:last-child { page-break-after: auto; }
    .header { text-align: center; border-bottom: 2px solid #111827; padding-bottom: 8px; margin-bottom: 12px; }
    .header h1 { margin: 0; font-size: 1.38em; letter-spacing: 2px; }
    .header h2 { margin: 4px 0 0; font-size: 1.15em; font-weight: 600; }
    .meta-grid {
      display: grid;
      grid-template-columns: repeat(3, 1fr);
      gap: 6px 12px;
      margin-bottom: 12px;
      padding-bottom: 8px;
      border-bottom: 1px dashed #6b7280;
    }
    .rp-mark { font-size: 1.55em; font-weight: 700; font-family: Georgia, serif; margin: 6px 0; }
    table { width: 100%; border-collapse: collapse; margin: 8px 0 14px; }
    th, td { border: 1px solid #374151; padding: 5px 8px; text-align: left; font-size: 0.94em; }
    th { background: #f3f4f6; font-weight: 600; }
    .num { text-align: right; font-variant-numeric: tabular-nums; }
    .section { margin-bottom: 10px; }
    .section-label { font-weight: 700; display: inline-block; min-width: 84px; }
    .footer-sign {
      display: flex;
      justify-content: space-between;
      margin-top: 24px;
      padding-top: 10px;
      border-top: 1px solid #374151;
      font-size: 0.92em;
    }
  `;
}

export default function ClinicalPrintModal() {
  const [job, setJob] = useState<PrintJobPayload | null>(null);
  const [settings, setSettings] = useState<PrintSettings>(() => loadSavedSettings('EMR', 'A4'));
  const [agentOnline, setAgentOnline] = useState(false);
  const [printers, setPrinters] = useState<string[]>([]);
  const [selectedPrinter, setSelectedPrinter] = useState<string>('');
  const [directPrinting, setDirectPrinting] = useState(false);

  const probeHardwareAgent = async () => {
    try {
      const res = await fetch('http://127.0.0.1:18180/printers');
      if (res.ok) {
        const data = (await res.json()) as { defaultPrinter: string; printers: string[] };
        setAgentOnline(true);
        setPrinters(data.printers || []);
        setSelectedPrinter((prev) => prev || data.defaultPrinter || data.printers?.[0] || '');
        return;
      }
    } catch {
      // agent not running
    }
    setAgentOnline(false);
    setPrinters([]);
  };

  useEffect(() => {
    registerPrintModalHandler((incoming) => {
      setJob(incoming);
      setSettings(loadSavedSettings(incoming.docKey, incoming.defaultPageSize));
      void probeHardwareAgent();
    });
    return () => registerPrintModalHandler(null);
  }, []);

  const handleDirectWindowsPrint = async () => {
    if (!job) return;
    setDirectPrinting(true);
    try {
      const res = await fetch('http://127.0.0.1:18180/command', {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'X-Agent-Token': 'newhis-local-agent-dev-token',
        },
        body: JSON.stringify({
          action: 'PRINT_DIRECT',
          jobId: crypto.randomUUID(),
          printerName: selectedPrinter,
          title: job.docTitle,
          paperSize: settings.paperSize,
          orientation: settings.orientation,
          marginMm: settings.marginMm,
          copies: settings.copies,
          fontSizePx: Math.max(9, settings.fontSizePx - 2),
          html: singlePageHtml,
        }),
      });
      const data = (await res.json()) as { ok: boolean; printer?: string; detail?: string };
      if (!res.ok || !data.ok) {
        throw new Error(data.detail || `打印代理返回 HTTP ${res.status}`);
      }
      message.success(`已直接发送至 Windows 打印机【${data.printer}】（零弹窗静默打印，${settings.copies} 份）`);
      setJob(null);
    } catch (e) {
      message.error(e instanceof Error ? e.message : '直连 Windows 打印失败');
    } finally {
      setDirectPrinting(false);
    }
  };

  const updateSettings = (patch: Partial<PrintSettings>) => {
    setSettings((prev) => {
      const next = { ...prev, ...patch };
      if (job) {
        try {
          localStorage.setItem(`${PREF_PREFIX}${job.docKey}`, JSON.stringify(next));
        } catch {
          // ignore storage quota errors
        }
      }
      return next;
    });
  };

  const singlePageHtml = useMemo(() => {
    if (!job) return '';
    return `
      ${settings.showHeader ? job.headerHtml : ''}
      ${job.bodyHtml}
      ${settings.showFooter ? job.footerHtml : ''}
    `;
  }, [job, settings.showHeader, settings.showFooter]);

  // 通过隐藏 iframe 精准出纸（不跳新标签页，直接调起 Windows 打印机选择框）
  const handlePrintNow = () => {
    if (!job) return;
    const iframe = document.createElement('iframe');
    iframe.style.position = 'fixed';
    iframe.style.right = '0';
    iframe.style.bottom = '0';
    iframe.style.width = '0';
    iframe.style.height = '0';
    iframe.style.border = '0';
    document.body.appendChild(iframe);

    const copiesHtml = Array.from({ length: Math.max(1, settings.copies) })
      .map(() => `<div class="his-page-copy">${singlePageHtml}</div>`)
      .join('');

    const doc = iframe.contentDocument || iframe.contentWindow?.document;
    if (!doc) {
      document.body.removeChild(iframe);
      return;
    }

    doc.open();
    doc.write(`<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="UTF-8" />
  <title>${job.docTitle}</title>
  <style>${buildClinicalStyles(settings)}</style>
</head>
<body>${copiesHtml}</body>
</html>`);
    doc.close();

    setTimeout(() => {
      iframe.contentWindow?.focus();
      iframe.contentWindow?.print();
      setTimeout(() => {
        if (document.body.contains(iframe)) {
          document.body.removeChild(iframe);
        }
      }, 1000);
    }, 120);
  };

  const paperDim = PAPER_MM[settings.paperSize];
  const sheetW = settings.orientation === 'portrait' ? paperDim.w : paperDim.h;
  const sheetH = settings.orientation === 'portrait' ? paperDim.h : paperDim.w;
  // 按预览区约 720px 宽自动折算基准比例，确保 A4 纵向/横向整张纸完整可见，切换方向肉眼立见变化
  const sheetPxW = sheetW * 3.7795;
  const sheetPxH = sheetH * 3.7795;
  const fitScale = Math.min(680 / sheetPxW, 560 / sheetPxH, 1);
  const effectiveScale = fitScale * (settings.zoomPct / 100);
  const scaledW = Math.round(sheetPxW * effectiveScale);
  const scaledH = Math.round(sheetPxH * effectiveScale);

  return (
    <Modal
      open={Boolean(job)}
      title={`打印设置与实时预览 — ${job?.docTitle ?? ''}`}
      width={1080}
      footer={null}
      onCancel={() => setJob(null)}
      styles={{ body: { padding: 0 } }}
      destroyOnClose
    >
      <div style={{ display: 'flex', height: '74vh', minHeight: 540 }}>
        {/* 左侧：Word 风格打印设置栏 */}
        <div
          style={{
            width: 280,
            flexShrink: 0,
            borderRight: '1px solid #e5e7eb',
            padding: 16,
            background: '#f8fafc',
            overflowY: 'auto',
          }}
        >
          <Space direction="vertical" size={14} style={{ width: '100%' }}>
            {agentOnline ? (
              <>
                <div>
                  <Text strong style={{ display: 'block', marginBottom: 6 }}>Windows 打印机</Text>
                  <Select
                    style={{ width: '100%' }}
                    value={selectedPrinter}
                    onChange={setSelectedPrinter}
                    options={printers.map((p) => ({ value: p, label: p }))}
                  />
                </div>
                <Button
                  type="primary"
                  size="large"
                  icon={<PrinterOutlined />}
                  loading={directPrinting}
                  block
                  onClick={() => void handleDirectWindowsPrint()}
                  style={{ height: 44, fontWeight: 600 }}
                >
                  打印
                </Button>
              </>
            ) : (
              <>
                <Button
                  type="primary"
                  size="large"
                  icon={<PrinterOutlined />}
                  block
                  onClick={handlePrintNow}
                  style={{ height: 44, fontWeight: 600 }}
                >
                  打印
                </Button>
                <Text type="secondary" style={{ fontSize: 12 }}>
                  未检测到本机打印代理 (127.0.0.1:18180)，已自动使用浏览器打印。
                </Text>
              </>
            )}

            <Divider style={{ margin: '4px 0' }} />

            <div>
              <Text strong style={{ display: 'block', marginBottom: 6 }}>纸张大小</Text>
              <Select
                style={{ width: '100%' }}
                value={settings.paperSize}
                onChange={(v) => updateSettings({ paperSize: v })}
                options={[
                  { value: 'A4', label: 'A4 (210 × 297 mm)' },
                  { value: 'A5', label: 'A5 (148 × 210 mm · 处方/住院证)' },
                  { value: 'B5', label: 'B5 (176 × 250 mm)' },
                ]}
              />
            </div>

            <div>
              <Text strong style={{ display: 'block', marginBottom: 6 }}>纸张方向</Text>
              <Radio.Group
                block
                optionType="button"
                buttonStyle="solid"
                value={settings.orientation}
                onChange={(e) => updateSettings({ orientation: e.target.value })}
                options={[
                  { value: 'portrait', label: '纵向' },
                  { value: 'landscape', label: '横向' },
                ]}
              />
            </div>

            <div>
              <Text strong style={{ display: 'block', marginBottom: 6 }}>页边距</Text>
              <Select
                style={{ width: '100%' }}
                value={settings.marginMm}
                onChange={(v) => updateSettings({ marginMm: v })}
                options={[
                  { value: 6, label: '窄边距 (6 mm)' },
                  { value: 12, label: '标准边距 (12 mm)' },
                  { value: 20, label: '宽边距 (20 mm)' },
                ]}
              />
            </div>

            <Space style={{ width: '100%', justifyContent: 'space-between' }}>
              <Text strong>打印份数</Text>
              <InputNumber
                min={1}
                max={5}
                value={settings.copies}
                onChange={(v) => updateSettings({ copies: v ?? 1 })}
                style={{ width: 90 }}
              />
            </Space>

            <Space style={{ width: '100%', justifyContent: 'space-between' }}>
              <Text strong>正文字号</Text>
              <Select
                style={{ width: 90 }}
                value={settings.fontSizePx}
                onChange={(v) => updateSettings({ fontSizePx: v })}
                options={[12, 13, 14, 15].map((s) => ({ value: s, label: `${s} px` }))}
              />
            </Space>

            <Space style={{ width: '100%', justifyContent: 'space-between' }}>
              <Text strong>预览缩放</Text>
              <Select
                style={{ width: 90 }}
                value={settings.zoomPct}
                onChange={(v) => updateSettings({ zoomPct: v })}
                options={[75, 100, 125, 150].map((z) => ({ value: z, label: `${z}%` }))}
              />
            </Space>

            <Divider style={{ margin: '4px 0' }} />

            <Space style={{ width: '100%', justifyContent: 'space-between' }}>
              <Text>显示医院抬头</Text>
              <Switch checked={settings.showHeader} onChange={(v) => updateSettings({ showHeader: v })} />
            </Space>

            <Space style={{ width: '100%', justifyContent: 'space-between' }}>
              <Text>显示底部署名栏</Text>
              <Switch checked={settings.showFooter} onChange={(v) => updateSettings({ showFooter: v })} />
            </Space>
          </Space>
        </div>

        {/* 右侧：仿真纸张实时预览区 */}
        <div
          style={{
            flex: 1,
            background: '#525659',
            overflow: 'auto',
            padding: 20,
            display: 'flex',
            flexDirection: 'column',
            alignItems: 'center',
          }}
        >
          <div style={{ color: '#e2e8f0', fontSize: 12, marginBottom: 12 }}>
            {`${settings.paperSize} ${settings.orientation === 'portrait' ? '纵向' : '横向'}（${sheetW} × ${sheetH} mm）· 页边距 ${settings.marginMm} mm · 共 ${settings.copies} 份`}
          </div>
          <div style={{ width: scaledW, height: scaledH, flexShrink: 0, position: 'relative' }}>
            <div
              style={{
                width: `${sheetW}mm`,
                minHeight: `${sheetH}mm`,
                background: '#ffffff',
                boxShadow: '0 8px 28px rgba(0, 0, 0, 0.35)',
                padding: `${settings.marginMm}mm`,
                transform: `scale(${effectiveScale})`,
                transformOrigin: 'top left',
                transition: 'all 0.15s ease',
              }}
            >
              <style>{buildClinicalStyles(settings)}</style>
              <div dangerouslySetInnerHTML={{ __html: singlePageHtml }} />
            </div>
          </div>
        </div>
      </div>
    </Modal>
  );
}
