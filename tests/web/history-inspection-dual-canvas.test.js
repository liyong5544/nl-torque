const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const { buildDualAxisPlotModel } = require('../../web/dual-axis-plot-model.js');
const source = fs.readFileSync(path.join(__dirname, '../../web/app.js'), 'utf8');
const section = (start, end) => source.slice(source.indexOf(start), source.indexOf(end, source.indexOf(start)));

const plots = {};
const canvases = { 'inspection-curve': {} };
const context = vm.createContext({
  document: { getElementById: id => canvases[id] || null },
  tools: [], inspectionSelectedId: 1, unit: 'N·m', displayTorque: x => x, currentAccount: null,
  setCanvasPlot: (canvas, plot) => { plots.live = plot; },
  buildDualAxisPlotModel, escapeText: x => String(x), torque: x => String(x)
});
vm.runInContext(section('// Coordinates retain each original sample index', '\nlet inspectionResultBusy='), context);
context.drawInspectionCurves({ curves: [{ samples: [1, 2], angleSamples: [0, 120], duration: 1, value: 2 }], angleTargetDegrees: 90, angleTolerancePercent: 3 });
assert.ok(plots.live.angleAxisMin < 0 && plots.live.angleAxisMax > 120);
assert.equal(plots.live.angleHlines.length, 3);
assert.equal(plots.live.series[0].color, plots.live.series[1].color);
assert.equal(plots.live.series[1].axis, 'angle');
context.drawInspectionCurves({ curves: [{ samples: [1], angleSamples: null, duration: 1, value: 1 }] });
assert.equal(plots.live.angleAxisMin, undefined);
context.drawInspectionCurves({ curves: [{ samples: [1], angleSamples: [null], duration: 1, value: 1 }], angleTargetDegrees: 90, angleTolerancePercent: 3 });
assert.equal(plots.live.series.filter(s=>s.axis==='angle').length, 0);
assert.equal(plots.live.angleHlines.length, 3);
context.drawInspectionCurves({ curves: [{ samples: [1, 2, 3, 4, 5], angleSamples: [10, 20, null, 30, 40], duration: 1, value: 5 }] });
let angleSeries=plots.live.series.filter(s=>s.axis==='angle');
assert.deepEqual(Array.from(angleSeries, segment => segment.coords.length), [2, 2]);
assert.equal(angleSeries[0].color, angleSeries[1].color);
assert.equal(angleSeries[0].coords[1][0], 55 + 725 / 4);
assert.equal(angleSeries[1].coords[0][0], 55 + 725 * 3 / 4);
const attempts = Array.from({length: 5}, (_, i) => ({attempt:i+1, result:i===1?'不合格':'合格', value:40+i, samples:[1,2,3], angleSamples:[10,null,30], sampleIndices:[0,5,9], originalCount:10, duration:1}));
context.currentAccount = {role:'工程师'};
context.drawInspectionCurves({curves:[attempts[0],attempts[2]], attemptCurves:attempts});
let torqueSeries=plots.live.series.filter(s=>s.axis==='torque');angleSeries=plots.live.series.filter(s=>s.axis==='angle');
assert.equal(torqueSeries.length, 5);
assert.equal(new Set(torqueSeries.map(s => s.color)).size, 5);
assert.equal(torqueSeries[1].color, angleSeries[2].color);
assert.equal(torqueSeries[1].coords[2][0], angleSeries[3].coords[0][0]);
assert.equal(angleSeries[3].measurement, 2);
context.currentAccount = {role:'操作员'};
context.drawInspectionCurves({curves:[attempts[0],attempts[2]], attemptCurves:attempts});
assert.equal(plots.live.series.filter(s=>s.axis==='torque').length, 2);
assert.equal(plots.live.series.find(s=>s.axis==='torque').measurement, null);

const pathCalls = [];
const drawing = new Proxy({}, { get: (target, key) => target[key] || ((...args) => pathCalls.push([key, ...args])), set: (target, key, value) => (target[key] = value, true) });
const historyContext = vm.createContext({
  angleRange: null, angleCanvas: { getBoundingClientRect: () => ({ width: 800, height: 320 }) }, angleContext: drawing,
  window: { devicePixelRatio: 1 }, series: [{ angles: [10, 20, null, 30, 40], rate: 1000, color: '#123' }],
  hidden: new Set(), start: 0, windowMs: 5,
  significant: value => Number.isFinite(value) ? Number(value.toPrecision(3)).toString() : '--'
});
vm.runInContext(section('function drawAnalysisAngles(){', '\nconst axis=d.querySelector'), historyContext);
historyContext.drawAnalysisAngles();
const curvePath = pathCalls.slice(pathCalls.findIndex(call => call[0] === 'clip') + 1);
assert.deepEqual(curvePath.filter(call => call[0] === 'moveTo' || call[0] === 'lineTo').map(call => call[0]), ['moveTo', 'lineTo', 'moveTo', 'lineTo'], 'history angle path restarts after a gap');

vm.runInContext(section('function historyCurveColor(key){', '\nasync function viewHistoryCurves()'), context);
const colorA = context.historyCurveColor('record-a');
context.historyCurveColor('record-b');
assert.equal(context.historyCurveColor('record-a'), colorA, 'color is independent of order');
const history = section('async function viewHistoryCurves(){', '\nlet reportIsWindows=');
assert.match(history, /\/api\/v1\/inspection\/curves\?id=/);
assert.match(history, /data-analysis-plot/);
assert.match(history, /data-analysis-angle/);
assert.match(history, /item\.recordingKey\|\|/);
assert.match(history, /暂无角度数据/);
const live = section('async function pollTorqueTest(){', '\nasync function refreshCurveStorageSetting()');
assert.match(live, /angleRaw\.slice\(testDisplayBaseline\)/);
assert.match(live, /setCanvasPlot\(curve,testFrozenPlot\)/);
assert.doesNotMatch(live, /data-plot=test-angle/);
async function checkPolling() {
  const requests = [];
  const response = data => ({ok:true, json:async()=>data});
  const pollContext = vm.createContext({
    page:'inspection', inspectionSelectedId:1, currentAccount:{role:'工程师'}, tools:[], URLSearchParams,
    document:{getElementById:()=>null}, updateMeasurementAnalysis:()=>{}, drawInspectionCurves:()=>{},
    fetch:url=>new Promise(resolve=>requests.push({url,resolve}))
  });
  vm.runInContext(section('let inspectionResultBusy=', '\nasync function inspectionCommand('), pollContext);
  const status = (runId, curves) => ({runId, attemptCurves:curves, curves:[], attempts:curves.length, successes:0});
  let poll = pollContext.pollInspectionResult();
  requests.shift().resolve(response(status('a', attempts.slice(0,2)))); await poll;
  assert.equal(vm.runInContext('inspectionCurveCache.curves.length',pollContext),2);
  poll = pollContext.pollInspectionResult();
  assert.match(requests[0].url,/afterAttempt=2/);
  requests.shift().resolve(response(status('a', attempts.slice(2,5)))); await poll;
  assert.equal(vm.runInContext('inspectionCurveCache.curves.length',pollContext),5);
  poll = pollContext.pollInspectionResult();
  requests.shift().resolve(response(status('b', attempts.slice(0,1)))); await poll;
  assert.equal(vm.runInContext('inspectionCurveCache.curves.length',pollContext),1, 'new start resets cached curves');
  poll = pollContext.pollInspectionResult();
  pollContext.currentAccount={role:'操作员'};
  requests.shift().resolve(response(status('b', attempts.slice(1,2)))); await poll;
  assert.match(requests[0].url,/includeAttempts=false/, 'role change during request triggers refresh');
  requests.shift().resolve(response(status('b', []))); await new Promise(resolve=>setImmediate(resolve));
  pollContext.currentAccount={role:'工程师'};
  vm.runInContext('resetInspectionCurveCache()',pollContext);
  poll = pollContext.pollInspectionResult();
  assert.doesNotMatch(requests[0].url,/afterAttempt=/);
  requests.shift().resolve(response(status('b', attempts.slice(0,3)))); await poll;
  assert.equal(vm.runInContext('inspectionCurveCache.curves.length',pollContext),3, 'engineer restores all curves');
  poll = pollContext.pollInspectionResult(); pollContext.inspectionSelectedId=2;
  requests.shift().resolve(response(status('b', attempts))); await poll;
  assert.match(requests[0].url,/toolId=2/, 'tool change during request refreshes selected tool');
  requests.shift().resolve(response(status('c', attempts.slice(0,1)))); await new Promise(resolve=>setImmediate(resolve));
  assert.equal(vm.runInContext('inspectionCurveCache.toolId',pollContext),2);
  poll = pollContext.pollInspectionResult();
  vm.runInContext('resetInspectionCurveCache()',pollContext);
  requests.shift().resolve(response(status('c', attempts))); await poll;
  assert.doesNotMatch(requests[0].url,/afterAttempt=/, 'old response after start cannot restore old cache');
  requests.shift().resolve(response(status('new', []))); await new Promise(resolve=>setImmediate(resolve));
  assert.equal(vm.runInContext('inspectionCurveCache.runId',pollContext),'new');
  assert.equal(vm.runInContext('inspectionCurveCache.curves.length',pollContext),0);
}
checkPolling().then(()=>console.log('history and inspection checks passed')).catch(error=>{console.error(error);process.exitCode=1});
