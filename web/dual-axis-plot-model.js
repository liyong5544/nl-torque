(function (root, factory) {
  if (typeof module === 'object' && module.exports) module.exports = factory();
  else root.buildDualAxisPlotModel = factory().buildDualAxisPlotModel;
})(typeof globalThis === 'object' ? globalThis : this, function () {
  function numericValue(value) {
    if (value && typeof value === 'object') value = value.value ?? value.angle ?? value.degrees;
    if (value == null || (typeof value === 'string' && value.trim() === '')) return null;
    if (typeof value !== 'number' && typeof value !== 'string') return null;
    const number = Number(value);
    return Number.isFinite(number) ? number : null;
  }

  function values(input) {
    return Array.isArray(input) ? input.map(numericValue) : [];
  }

  function buildDualAxisPlotModel({
    torque = [], angles = [], torqueTarget = null, torqueLower = null, torqueUpper = null,
    angleTarget = null, angleTolerancePercent = null
  } = {}) {
    const torqueValues = values(torque);
    const angleValues = values(angles);
    const target = numericValue(angleTarget);
    const tolerance = numericValue(angleTolerancePercent);
    const hasAngle = angleValues.some(Number.isFinite) || Number.isFinite(target);
    const hasAngleLimits = hasAngle && Number.isFinite(target) && Number.isFinite(tolerance) && tolerance >= 0 && tolerance < 100;
    return {
      torque: torqueValues,
      angle: angleValues,
      hasAngle,
      torqueTarget: numericValue(torqueTarget),
      torqueLower: numericValue(torqueLower),
      torqueUpper: numericValue(torqueUpper),
      angleTarget: Number.isFinite(target) ? target : null,
      angleLower: hasAngleLimits ? Number((target * (1 - tolerance / 100)).toFixed(2)) : null,
      angleUpper: hasAngleLimits ? Number((target * (1 + tolerance / 100)).toFixed(2)) : null
    };
  }

  return { buildDualAxisPlotModel };
});
