# 跨平台信号处理

纯 .NET 类库，不依赖 WPF、操作系统接口或采集 SDK。输入均为已完成传感器换算、方向处理和滤波的扭矩，存储及算法内部统一使用 N·m。

## 最大值：MaximumTorqueAlgorithm.cs

`MaximumTorqueAlgorithm.Evaluate(samples, target)` 扫描完整测量片段，取绝对值最大点并保留原始正负号；同幅值保留首次位置。仅当幅值严格大于目标值的 50% 时 `Confirmed=true`。未达到门槛时仍保留实测最大值及索引，`FailureReason` 为“未达到有效峰值门槛”。也可通过 `Append` 和 `Current` 显示实时预览。

## 第一峰值：FirstPeakTorqueAlgorithm.cs

`FirstPeakTorqueAlgorithm.Evaluate(samples, target, sensitivity)` 在测量结束后按时间顺序扫描整个片段。候选峰幅值 P 必须严格大于目标值的 50%；随后出现谷底 V，使 P-V>sP；再出现回升幅值 R，使 R-V>sP。取第一个满足条件的候选峰，保留符号和原始样本索引。回落和回升均以候选峰 P 为比例基准。

`sensitivity` 支持 0.025、0.05、0.10，默认 0.05。取消旧版连续三点确认；不再在首次低于启动门槛时停止寻峰，而是在结束后搜索完整片段。未确认时返回值 0、索引 -1、`Confirmed=false`，原因“未检测到有效第一峰值”。这套新规则替代 v3 旧版 `PeakDetector`，不再与原 v2 第一峰值规则等同。

两种算法均为单次遍历，不要求把整段波形复制进内存。`PeakResult.cs` 定义共同的返回结果。

## 测量分段与接入

`storage/Services/TestSessionService.cs` 负责分段：任意一个滤波后采样点幅值严格超过固定启动门槛时触发；连续低于该门槛默认 200 ms 后结束；期间达到或超过门槛会打断连续低于的计时，门槛本身不变。会话保留门槛前后窗口，结束后在后台保存任务中调用两个算法，避免在采集回调线程扫描暂存波形。有效性与上下限判定分开，无效峰值不能累计为点检合格。

第一峰值灵敏度通过 `TestSessionService.TryStart`、`InspectionAutomaticTest.Start` 的可选参数传入；点检 HTTP 启动使用所选工具保存的参数。工具高级设置已持久化 `MeasurementDurationMs`（100/200/500 ms，默认 200）和 `PeakSensitivity`（0.025/0.05/0.10，默认 0.05）；默认从选定工具读取，自动点检每轮保持使用本次启动时的工具参数快照。网页仅在第一峰值模式显示灵敏度。

## 统一滤波

`MovingAverageFilter.Apply(value, windowSize)`：移动平均，支持 1、5、10、20、40、50 点，其他窗口按 1 点处理；窗口改变时清空历史。活动业务代码统一引用该实现，原 v2 和 v3 内的 v2 归档源码保持不变。

## 局部验证

- `tests/devices/DeviceChecks.csproj`：最大值、符号、同幅值、50%严格边界、第一峰值三档灵敏度、回落/回升严格边界及取消三点确认。
- `StorageChecks.dll --session-only`：会话回归，以及固定门槛、严格触发、连续 200 ms 结束、结束后搜索与无效峰判定。
- `StorageChecks.dll --inspection-only`：自动循环、不合格忽略、三次合格保存、断连/丢样及失败重试。

以上是本地检查；实际 Windows 采集卡与真实扭矩波形尚未联调。
