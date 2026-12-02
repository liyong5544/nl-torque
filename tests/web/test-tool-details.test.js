const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const root = path.join(__dirname, '../..');
const source = fs.readFileSync(path.join(root, 'web/app.js'), 'utf8');
const styles = fs.readFileSync(path.join(root, 'web/styles.css'), 'utf8');
const section = (start, end) => {
  const from = source.indexOf(start);
  const to = source.indexOf(end, from);
  assert.ok(from >= 0 && to > from, `missing section ${start}`);
  return source.slice(from, to);
};
const context = vm.createContext({
  unit: 'N·m',
  currentAccount: {role: '工程师'},
  toolTypes: [],
  displayTorque: value => context.unit === 'kgf·cm' ? value / 0.0980665 : value,
  significant: (value,digits=3) => Number.isFinite(value) ? Number(value.toPrecision(digits)).toString() : '--',
  torque: value => context.significant(context.displayTorque(value)) + ' ' + context.unit,
  escapeText: value => String(value ?? '').replace(/[&<>"']/g, char => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[char])),
  associatedSensorName: value => value || '---',
  typeImageUrl: type => '/type/' + type.name,
  displayDateTime: value => value
});
vm.runInContext(section('function toolToleranceLabel(', '\nfunction measurementAnalysisRows('), context);
vm.runInContext(section('function renderToolManagementLink(', '\nfunction showTestToolParameters('), context);

const tool = {
  id: 7, name: '测试工具', serial: 'SN-1', type: '手动', sensor: 'CH0', mode: '最大值',
  target: 10, tolerancePercent: 5, lower: 9.5, upper: 10.5,
  angle: {targetDegrees: 90, tolerancePercent: 3}
};
const limitRows = html => [...html.matchAll(/<div class="test-tool-limits-row">(.*?)<\/div>/g)].map(match => match[1]);
let html = context.renderTestToolDetails(tool);
let rows = limitRows(html);
assert.equal(rows.length, 2);
assert.doesNotMatch(html, /<\/?(?:table|thead|tbody|tr|th|td)\b/i);
assert.match(rows[0], /扭矩.*\(N·m\).*：<\/span><strong>10 ±5%<\/strong><span>\[9.5, 10.5\]<\/span>/);
assert.match(rows[1], /角度.*\(°\).*：<\/span><strong>90 ±3%<\/strong><span>\[87\.3, 92\.7\]<\/span>/);
assert.match(html, /工具管理/);
assert.match(html, /更多工具参数/);
assert.match(html, /测试模式：<\/dt><dd[^>]*>最大值/);
assert.match(context.renderTestToolDetails(tool, '第一峰值'), /测试模式：<\/dt><dd[^>]*>第一峰值/);

rows = limitRows(context.renderTestToolDetails({...tool, angle: null}));
assert.equal(rows.length, 2);
assert.match(rows[1], /角度.*<strong>---<\/strong><span>\[---, ---\]<\/span>/);
rows = limitRows(context.renderTestToolDetails({...tool, angle: {targetDegrees: 0, tolerancePercent: 0}}));
assert.match(rows[1], /<strong>0 ±0%<\/strong><span>\[0, 0\]<\/span>/);
rows = limitRows(context.renderTestToolDetails({...tool, angle: {targetDegrees: 90}}));
assert.match(rows[1], /<strong>90<\/strong><span>\[---, ---\]<\/span>/);
context.unit = 'kgf·cm';
rows = limitRows(context.renderTestToolDetails(tool));
assert.match(rows[0], /\(kgf·cm\).*<strong>102 ±5%<\/strong><span>\[96\.9, 107\]<\/span>/);
assert.match(context.renderTestToolDetails(null), /请选择工具/);
assert.doesNotMatch(context.renderTestToolDetails(tool, '最大值', false), /工具管理/);
assert.match(context.renderToolManagementLink(tool), /工具管理/);
assert.match(source, /renderTestToolDetails\(testTool, currentMeasurementMode\(\), mode!==['"]自动['"]\)/);
assert.match(source, /renderTestToolDetails\(chosen\?\.\[5\]\)/);
assert.match(styles, /\.test-tool-limits-row\s*\{[^}]*flex-wrap:\s*wrap/s);
assert.match(styles, /\.test-tool-limits-row\s*>\s*\*\s*\{[^}]*overflow-wrap:\s*anywhere/s);
console.log('test tool details checks passed');
