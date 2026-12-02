const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const {buildDualAxisPlotModel} = require('../../web/dual-axis-plot-model.js');
const source = fs.readFileSync(path.join(__dirname, '../../web/app.js'), 'utf8');
const section = (start, end) => source.slice(source.indexOf(start), source.indexOf(end, source.indexOf(start)));
const canvas = {_plot:null, getBoundingClientRect:()=>({left:0,top:0,width:800,height:320})};
const scatter = {};
const tool = {id:1, target:10,lower:9,upper:11,references:[{value:10,label:'目标',color:'#123'}],angle:{targetDegrees:90,tolerancePercent:5}};
let response = {toolId:1, running:true,phase:'running',sampleCount:5,sampleRateHz:5,curve:[0,1,2,3,4],angleCurve:[0,10,null,30,40],peakPlotIndex:3,peakValue:3,peakMode:'最大值'};
let tip;
const context = vm.createContext({
  page:'test', mode:'手动', selectedTestId:1, tools:[[null,null,null,null,null,tool]], unit:'N·m',
  document:{getElementById:()=>null,querySelector:s=>s==='canvas[data-plot=test]'?canvas:s==='canvas[data-plot=scatter]'?scatter:null},
  fetch:async()=>({ok:true,json:async()=>response}),
  setCanvasPlot:(c,p)=>{c._plot=p}, updateMeasurementAnalysis(){}, displayTorque:x=>x,
  significant:(value,digits=3)=>Number.isFinite(value)?Number(value.toPrecision(digits)).toString():'--',
   torque:x=>Number(x.toPrecision(3)).toString()+' N·m', buildDualAxisPlotModel, testSelectionPending:false,
  showCurvePointTooltip:(c,e,p,lines)=>{tip={p,lines}}, hideCurvePointTooltip:()=>{tip=null},
  paintCanvasPlot(){}, scatterZeroX:780, minimumTimeWindowSeconds:0.01
});
vm.runInContext(section('// Coordinates retain each original sample index', 'function drawInspectionCurves(data){'), context);
vm.runInContext(section('let torqueTestPolling=', 'async function torqueTestCommand('), context);
vm.runInContext(section('async function pollTorqueTest(){', '\nasync function refreshCurveStorageSetting()'), context);
vm.runInContext(section('function plotView(canvas){', 'function addPlotRestoreButton('), context);
async function run(){
  vm.runInContext('testDisplayOpen=true',context);
  await context.pollTorqueTest();
  let plot=canvas._plot;
  assert.equal(plot.series.length,3);
  assert.equal(plot.series[0].axis,'torque');
  assert.deepEqual(Array.from(plot.series.slice(1),x=>x.coords.length),[2,2]);
  assert.equal(plot.series[2].coords[0][0],55+725*3/4);
  assert.equal(plot.peak.x,plot.series[2].coords[0][0]);
  assert.equal(plot.hlines[0].value,10);
  assert.equal(plot.angleHlines.length,3);
  assert.equal(plot.series[0].color,plot.series[1].color);
  assert.deepEqual(Array.from(plot.series[1].dash),[7,4]);
  const point=plot.series[2].coords[0];
  context.curvePlotPoint(canvas,{clientX:point[0],clientY:point[1]});
  assert.ok(tip.lines.includes('角度 30 °'));
  assert.ok(tip.lines.includes('时间 0.7500 s'));
  context.pauseTestDisplay();
  await new Promise(resolve=>setImmediate(resolve));
  response={...response,curve:[0,9,9],angleCurve:[200,300,400]};
  await context.pollTorqueTest();
  assert.equal(canvas._plot,plot,'pause freezes the entire model');
  context.clearTestDisplay();
  await new Promise(resolve=>setImmediate(resolve));
  await context.pollTorqueTest();
  assert.equal(canvas._plot.series.length,0,'clear slices both signals at the same baseline');
  assert.equal(canvas._plot.angleHlines.length,3,'target remains after clear');
  response={...response,curve:[0,9,9,7],angleCurve:[200,300,400,50],sampleCount:4};
  await context.pollTorqueTest();
  assert.equal(canvas._plot.series.length,2);
  assert.equal(canvas._plot.series[0].coords[0][0],canvas._plot.series[1].coords[0][0]);
  vm.runInContext("mode='自动';testDisplayBaseline=0;testSegmentStarted=false",context);
  response={...response,curve:[1,2,3],angleCurve:[null,null,null]};
  await context.pollTorqueTest();
  assert.equal(canvas._plot.series.filter(x=>x.axis==='angle').length,0);
  assert.equal(canvas._plot.angleHlines.length,3);
  context.zoomPlotView(canvas,2,'y',{x:417.5,y:150});
  assert.equal(vm.runInContext('testCurveView.y',context),2);
  const zoomed=canvas._plot.series[0].coords[1];
  vm.runInContext('testCurveView.dy=0',context);
  const transformed=150+(zoomed[1]-150)*2;
  vm.runInContext(`testCurveView.dy=${150-transformed}`,context);
  context.curvePlotPoint(canvas,{clientX:zoomed[0],clientY:150});
  assert.ok(tip.lines.some(x=>x.startsWith('扭矩 ')&&x.endsWith(' N·m')));
  context.resetPlotView(canvas);
  assert.equal(vm.runInContext('testCurveView.y',context),1);
  const calls=[];
  const drawing=new Proxy({}, {get:(obj,key)=>obj[key]||((...args)=>{calls.push([key,...args]);return key==='measureText'?{width:10}:undefined}),set:(obj,key,value)=>(obj[key]=value,true)});
  const paintCanvas={...canvas,isConnected:true,width:800,height:320,getContext:()=>drawing};
  const painter=vm.createContext({window:{devicePixelRatio:1},unit:'N·m',scatterZeroX:780,plotView:()=>({x:1,y:2,dx:0,dy:20}),curveExtremaPreview:points=>points,significant:value=>Number.isFinite(value)?Number(value.toPrecision(3)).toString():'--'});
  vm.runInContext(section('function visibleCurvePreview(', 'function exitTorqueSystem()'),painter);
  paintCanvas._plot=plot;
  painter.paintCanvasPlot(paintCanvas);
  const rightLabels=calls.filter(c=>c[0]==='fillText'&&c[1]!=='角度 (°)');
  const expected=plot.angleAxisMin+(270-(150+(270-150-20)/2))/230*(plot.angleAxisMax-plot.angleAxisMin);
  assert.ok(rightLabels.some(c=>c[1]===Number(expected.toPrecision(3)).toString()),'right tick follows vertical zoom and pan');
  assert.ok(calls.some(c=>c[0]==='setLineDash'&&Array.isArray(c[1])&&c[1][0]===7),'angle uses a dashed path');
  assert.ok(calls.some(c=>c[0]==='arc'&&c[3]===5),'peak marker is painted with series');
  canvas._plot={...plot,kind:'inspection',series:plot.series.map(s=>({...s,measurement:7}))};
  context.curvePlotPoint(canvas,{clientX:point[0],clientY:point[1]});
  assert.ok(tip.lines.includes('第7次测量'));
  assert.ok(tip.lines.includes('角度 30 °'));
  canvas._plot.series[2].measurement=null;canvas._plot.series[2].passedIndex=2;
  context.curvePlotPoint(canvas,{clientX:point[0],clientY:point[1]});
  assert.ok(tip.lines.includes('第2次合格'));
  assert.doesNotMatch(source,/demoActive|demoCurves|demo-entry/);
  assert.match(source,/data\.platform==='ui-only'\?'界面预览 · 设备未启用'/);
  console.log('live dual-axis checks passed');
}
run().catch(error=>{console.error(error);process.exitCode=1});
