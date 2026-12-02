const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../web/app.js'), 'utf8');
const section = source.slice(source.indexOf('let unitConfirmed='), source.indexOf('setTimeout(pollAuthoritativeUnit,0)'));
assert.ok(section.startsWith('let unitConfirmed='));
const deferred = () => { let resolve, reject; const promise = new Promise((a, b) => { resolve = a; reject = b; }); return {promise, resolve, reject}; };
const response = (unit, ok = true) => ({ok, json: async () => ({unit, error: ok ? undefined : '失败'})});
const tick = () => new Promise(resolve => setImmediate(resolve));

async function main() {
  const control = {value: 'N·m', text: 'N·m', refreshTouchOptions() { this.text = this.value; }};
  const status = {hidden: true, textContent: '', style: {}, setAttribute() {}};
  const requests = [];
  const alerts = [];
  const ctx = vm.createContext({
    unit: 'N·m', testAxisMin: null, testAxisMax: null,
    inspectionColumnFilters: new Set(), inspectionTableRows: [], inspectionTableState: 'idle', inspectionTableRequest: 0,
    historyColumnFilters: new Set(), page: 'home', localStorage: {setItem() {}},
    document: {getElementById(id) {return id === 'unitSelect' ? control : id === 'unit-sync-status' ? status : null;}, createElement() {return status;}, body: {appendChild() {}}},
    render() {}, drawSensorView() {}, loadHistoryPage() {}, appAlert(message) {alerts.push(message);},
    fetch(url, options) {const pending = deferred(); requests.push({url, options, pending}); return pending.promise;}
  });
  vm.runInContext(section, ctx);

  control.value = 'kgf·cm'; control.text = 'kgf·cm';
  const delayed = ctx.changeTorqueUnit('kgf·cm');
  assert.equal(control.value, 'N·m'); assert.equal(control.text, 'N·m');
  assert.match(status.textContent, /同步/);
  await tick();
  requests.shift().pending.resolve(response('kgf·cm'));
  await delayed;
  assert.equal(control.value, 'kgf·cm'); assert.equal(control.text, 'kgf·cm');

  control.value = 'N·m'; control.text = 'N·m';
  const failed = ctx.changeTorqueUnit('N·m');
  assert.equal(control.value, 'kgf·cm'); assert.equal(control.text, 'kgf·cm');
  await tick(); requests.shift().pending.reject(new Error('network'));
  await tick(); requests.shift().pending.resolve(response('kgf·cm'));
  await failed;
  assert.equal(control.value, 'kgf·cm'); assert.equal(control.text, 'kgf·cm');
  assert.match(alerts.at(-1), /失败/);

  control.value = 'N·m'; control.text = 'N·m';
  const unknown = ctx.changeTorqueUnit('N·m');
  await tick(); requests.shift().pending.reject(new Error('network'));
  await tick(); requests.shift().pending.reject(new Error('network'));
  await unknown;
  assert.equal(control.value, 'kgf·cm'); assert.equal(control.text, 'kgf·cm');
  assert.match(status.textContent, /未知/);
  assert.equal(vm.runInContext('unitConfirmed', ctx), false);

  control.value = 'N·m'; control.text = 'N·m';
  const poll = ctx.pollAuthoritativeUnit();
  await tick(); requests.shift().pending.resolve(response('kgf·cm')); await poll;
  assert.equal(control.value, 'kgf·cm'); assert.equal(control.text, 'kgf·cm');
  assert.equal(vm.runInContext('unitConfirmed', ctx), true);

  const stalePoll = ctx.pollAuthoritativeUnit();
  await tick(); const staleRead = requests.shift();
  const switchDuringPoll = ctx.changeTorqueUnit('N·m');
  await tick(); const write = requests.shift();
  write.pending.resolve(response('N·m')); await switchDuringPoll;
  staleRead.pending.resolve(response('kgf·cm')); await stalePoll;
  assert.equal(control.value, 'N·m'); assert.equal(control.text, 'N·m');
  assert.match(source, /unitControl\.value=unit;enhanceTouchSelect\(unitControl\);unitControl\.refreshTouchOptions/);
  console.log('unit sync checks passed');
}
main().catch(error => { console.error(error); process.exitCode = 1; });
