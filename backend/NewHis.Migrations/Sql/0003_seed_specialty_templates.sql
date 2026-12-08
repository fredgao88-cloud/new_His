-- ============================================================================
-- 专科特色组套模板种子数据（01中医科 + 消化内科）
-- ============================================================================

INSERT INTO dict_order_template (name, pinyin_code, scope, dept_id, items_json, is_active)
SELECT
    '消化内科-胃肠镜术前检查一键套餐',
    'XHNKWCJSQJC',
    'DEPT',
    d.id,
    '[
      {"itemType":"LAB","itemName":"血常规（五分类）","frequency":"STAT","quantity":1,"unit":"次"},
      {"itemType":"LAB","itemName":"凝血四项","frequency":"STAT","quantity":1,"unit":"次"},
      {"itemType":"LAB","itemName":"传染病四项（乙肝/丙肝/梅毒/HIV）","frequency":"STAT","quantity":1,"unit":"次"},
      {"itemType":"LAB","itemName":"肝肾功能生化全项","frequency":"STAT","quantity":1,"unit":"次"},
      {"itemType":"EXAM","itemName":"常规心电图检查","frequency":"STAT","quantity":1,"unit":"次"},
      {"itemType":"EXAM","itemName":"无痛电子胃肠镜检查","frequency":"STAT","quantity":1,"unit":"次"}
    ]'::jsonb,
    TRUE
FROM sys_dept d
WHERE d.code = '02'
  AND NOT EXISTS (SELECT 1 FROM dict_order_template WHERE name = '消化内科-胃肠镜术前检查一键套餐');

INSERT INTO dict_order_template (name, pinyin_code, scope, dept_id, items_json, is_active)
SELECT
    '01中医科-脾胃调理协定方（7剂）',
    'ZYKPWTLXDF',
    'DEPT',
    d.id,
    '[
      {"itemType":"HERBAL","itemName":"党参","singleDoseQty":15,"herbalDoses":7,"unit":"g","decoctionMethod":"HOSPITAL_DECOCT"},
      {"itemType":"HERBAL","itemName":"炒白术","singleDoseQty":12,"herbalDoses":7,"unit":"g","decoctionMethod":"HOSPITAL_DECOCT"},
      {"itemType":"HERBAL","itemName":"茯苓","singleDoseQty":15,"herbalDoses":7,"unit":"g","decoctionMethod":"HOSPITAL_DECOCT"},
      {"itemType":"HERBAL","itemName":"炙甘草","singleDoseQty":6,"herbalDoses":7,"unit":"g","decoctionMethod":"HOSPITAL_DECOCT"},
      {"itemType":"HERBAL","itemName":"陈皮","singleDoseQty":10,"herbalDoses":7,"unit":"g","decoctionMethod":"HOSPITAL_DECOCT"}
    ]'::jsonb,
    TRUE
FROM sys_dept d
WHERE d.code = '01'
  AND NOT EXISTS (SELECT 1 FROM dict_order_template WHERE name = '01中医科-脾胃调理协定方（7剂）');

INSERT INTO dict_order_template (name, pinyin_code, scope, dept_id, items_json, is_active)
SELECT
    '01中医科-针灸理疗常规治疗套餐',
    'ZYKZJLLZLTC',
    'DEPT',
    d.id,
    '[
      {"itemType":"TREATMENT","itemName":"普通针刺","frequency":"QD","quantity":1,"unit":"次"},
      {"itemType":"TREATMENT","itemName":"艾灸治疗","frequency":"QD","quantity":1,"unit":"次"},
      {"itemType":"TREATMENT","itemName":"红外线理疗","frequency":"QD","quantity":1,"unit":"次"}
    ]'::jsonb,
    TRUE
FROM sys_dept d
WHERE d.code = '01'
  AND NOT EXISTS (SELECT 1 FROM dict_order_template WHERE name = '01中医科-针灸理疗常规治疗套餐');
