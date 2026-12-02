using Nl.Torque.SignalProcessing;
static void Check(bool condition, string name) { if(!condition)throw new Exception("FAIL: "+name);Console.WriteLine("PASS: "+name); }
var filter=new MovingAverageFilter();
var window = SampleWindowStatistics.Calculate([new(1, 1, 1), new(2, 3, 3), new(3, 5, 5)], 1);
Check(window.Rate == 1 && window.Minimum == 3 && window.Maximum == 5 && window.StandardDeviation == 1, "监视统计限定显示窗口并保持总体标准差");
Check(SampleWindowStatistics.Calculate([new(1, 1, null)], 5).StandardDeviation is null, "未标定监视数据不产生扭矩统计");
Check(filter.Apply(1,5)==1&&filter.Apply(3,5)==2,"移动平均预热");
Check(filter.Apply(10,10)==10&&filter.Apply(12,1)==12,"窗口改变重置");
Check(MovingAverageFilter.NormalizeWindow(3)==1,"非法窗口回退");
var maximum=MaximumTorqueAlgorithm.Evaluate(new[]{10d,1,-20,0},20);
Check(maximum.Confirmed&&maximum.Value==-20&&maximum.SampleIndex==2,"最大值完整片段与符号");
Check(MaximumTorqueAlgorithm.Evaluate(new[]{10d,-10},10).SampleIndex==0,"同幅值保留首次");
var low=MaximumTorqueAlgorithm.Evaluate(new[]{40d,50},100);
Check(!low.Confirmed&&low.Value==50&&low.FailureReason is not null,"50%等值无效且保留实测最大值");
Check(MaximumTorqueAlgorithm.Evaluate(new[]{50.01},100).Confirmed,"严格超过50%有效");
foreach(var sensitivity in new[]{.025,.05,.10}) {
 var p=FirstPeakTorqueAlgorithm.Evaluate(new[]{0d,100,100*(1-sensitivity)-.01,100.01,150,0},100,sensitivity);
 Check(p.Confirmed&&p.Value==100&&p.SampleIndex==1,$"灵敏度{sensitivity}首个有效峰而非全局最大值");
}
Check(!FirstPeakTorqueAlgorithm.Evaluate(new[]{100d,95,0},100).Confirmed,"必须回升，直接卸载无峰");
Check(!FirstPeakTorqueAlgorithm.Evaluate(new[]{100d,95,100},100).Confirmed,"回落恰好5%不确认");
Check(!FirstPeakTorqueAlgorithm.Evaluate(new[]{100d,90,95},100).Confirmed,"回升恰好峰值5%不确认");
Check(FirstPeakTorqueAlgorithm.Evaluate(new[]{100d,90,95.01},100).Confirmed,"单点回落回升即可，无三点条件");
var skip=FirstPeakTorqueAlgorithm.Evaluate(new[]{40d,10,30,100,90,96},100);
Check(skip.Confirmed&&skip.Value==100&&skip.SampleIndex==3,"排除目标50%以下小峰");
Check(!FirstPeakTorqueAlgorithm.Evaluate(new[]{50d,40,49},100).Confirmed,"候选峰恰好目标50%无效");
var negative=FirstPeakTorqueAlgorithm.Evaluate(new[]{-100d,-90,-96},100);
Check(negative.Confirmed&&negative.Value==-100,"第一峰值保留负号");
try {FirstPeakTorqueAlgorithm.Evaluate(new[]{100d},100,.03);throw new Exception("非法灵敏度未拒绝");}catch(ArgumentOutOfRangeException){}
Console.WriteLine("PASS: 非法灵敏度拦截");

TransportBoundaryChecks.Run();
