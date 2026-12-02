const assert = require('node:assert/strict');
const { buildDualAxisPlotModel } = require('../../web/dual-axis-plot-model.js');

const model = buildDualAxisPlotModel({
  torque: [10, 20, 30],
  angles: [80, 90, 100],
  torqueTarget: 20,
  torqueLower: 19,
  torqueUpper: 21,
  angleTarget: 90,
  angleTolerancePercent: 3
});

assert.equal(model.hasAngle, true);
assert.deepEqual(model.torque, [10, 20, 30]);
assert.deepEqual(model.angle, [80, 90, 100]);
assert.equal(model.angleLower, 87.3);
assert.equal(model.angleUpper, 92.7);
assert.equal(buildDualAxisPlotModel({ torque: [10], angles: [] }).hasAngle, false);

const missing = buildDualAxisPlotModel({
  torque: [null, undefined, '', '  ', {}, { value: null }],
  angles: [null, undefined, '', ' \t', {}, { value: null }],
  torqueTarget: null,
  torqueLower: '  ',
  torqueUpper: {},
  angleTarget: '  ',
  angleTolerancePercent: '  '
});
assert.deepEqual(missing.torque, [null, null, null, null, null, null]);
assert.deepEqual(missing.angle, [null, null, null, null, null, null]);
assert.equal(missing.hasAngle, false);
for (const field of ['torqueTarget', 'torqueLower', 'torqueUpper', 'angleTarget', 'angleLower', 'angleUpper']) {
  assert.equal(missing[field], null, field);
}
const defaults = buildDualAxisPlotModel();
assert.equal(defaults.torqueTarget, null);
assert.equal(defaults.torqueLower, null);
assert.equal(defaults.torqueUpper, null);

const zero = buildDualAxisPlotModel({
  torque: [0, '0', { value: 0 }],
  angles: [0, '0', { angle: 0 }, { degrees: '0' }],
  torqueTarget: 0,
  torqueLower: '0',
  torqueUpper: { value: 0 },
  angleTarget: '0',
  angleTolerancePercent: '0'
});
assert.deepEqual(zero.torque, [0, 0, 0]);
assert.deepEqual(zero.angle, [0, 0, 0, 0]);
assert.equal(zero.hasAngle, true);
for (const field of ['torqueTarget', 'torqueLower', 'torqueUpper', 'angleTarget', 'angleLower', 'angleUpper']) {
  assert.equal(zero[field], 0, field);
}

const numeric = buildDualAxisPlotModel({ angles: [{ value: '12.5' }, { angle: 8 }, { degrees: ' 9 ' }], angleTarget: '90', angleTolerancePercent: '3' });
assert.deepEqual(numeric.angle, [12.5, 8, 9]);
assert.equal(numeric.angleLower, 87.3);
assert.equal(numeric.angleUpper, 92.7);
assert.equal(buildDualAxisPlotModel({ angleTarget: 90, angleTolerancePercent: ' ' }).angleLower, null);
console.log('dual-axis plot model checks passed');
