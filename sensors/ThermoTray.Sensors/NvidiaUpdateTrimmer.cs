using System.Reflection;
using LibreHardwareMonitor.Hardware;

namespace ThermoTray.Sensors;

/// <summary>
/// 停用 LibreHardwareMonitor 每次更新 NVIDIA GPU 時，ThermoTray 用不到卻最昂貴的查詢。
/// <para>
/// 實測 RTX 4080 每次 <c>Update()</c> 約 35 ms CPU，其中 NvAPI 功耗拓撲約 25 ms；NVML 的 PCIe 流量另外阻塞約 58 ms。
/// 上游沒有公開選項，但 <c>NvidiaGpu.Update()</c> 會略過值為 null 的欄位，因此以反射清除這些欄位。
/// 欄位名稱對應 LibreHardwareMonitorLib 0.9.6；升級後若欄位不存在，只會個別略過並維持完整更新。
/// </para>
/// </summary>
internal static class NvidiaUpdateTrimmer
{
    private const BindingFlags InstanceField = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>時脈、電壓、功耗與 NVML（封裝功耗、PCIe 流量）：主程式從不顯示。</summary>
    private static readonly string[] UnusedFields = ["_powers", "_clocks", "_coreVoltage", "_nvmlDevice"];

    /// <summary>
    /// 停用不需要的查詢，並將不再更新的感測器加入 <paramref name="suspended"/>。
    /// 這些感測器仍保留最後一次的數值，呼叫者絕不可再輸出，否則會變成過期的假資料。
    /// </summary>
    public static void Trim(IComputer computer, ISet<ISensor> suspended)
    {
        foreach (var hardware in computer.Hardware)
        {
            if (hardware.HardwareType != HardwareType.GpuNvidia)
            {
                continue;
            }

            foreach (var field in UnusedFields)
            {
                Clear(hardware, field, suspended);
            }

            // D3D 節點使用率是「GPU Core」讀不到時的備援；只有 GPU Core 已有有效讀值時才停用
            if (HasCoreLoad(hardware) && FindField(hardware, "_gpuNodeUsage") is { } nodes)
            {
                var nodeSensors = SensorsIn(nodes.GetValue(hardware));
                if (Clear(hardware, "_d3dDeviceId", suspended))
                {
                    suspended.UnionWith(nodeSensors);
                }
            }
        }
    }

    private static bool HasCoreLoad(IHardware hardware) =>
        hardware.Sensors.Any(sensor => sensor is { SensorType: SensorType.Load, Name: "GPU Core", Value: >= 0f and <= 100f });

    private static FieldInfo? FindField(IHardware hardware, string name) => hardware.GetType().GetField(name, InstanceField);

    private static bool Clear(IHardware hardware, string name, ISet<ISensor> suspended)
    {
        try
        {
            if (FindField(hardware, name) is not { } field
                || (field.FieldType.IsValueType && Nullable.GetUnderlyingType(field.FieldType) is null))
            {
                return false;
            }

            var sensors = SensorsIn(field.GetValue(hardware));
            field.SetValue(hardware, null);
            suspended.UnionWith(sensors);
            return true;
        }
        catch (Exception exception) when (exception is FieldAccessException or TargetException or ArgumentException)
        {
            // 無法停用時維持完整更新，只是比較耗電，不影響讀值
            return false;
        }
    }

    private static List<ISensor> SensorsIn(object? value) => value switch
    {
        ISensor sensor => [sensor],
        // 陣列中可能有上游無法命名而留下的 null 元素
        IEnumerable<ISensor?> sensors => sensors.OfType<ISensor>().ToList(),
        _ => [],
    };
}
