using System.Collections.Frozen;

namespace Acoubyte.AudioBridge;

internal sealed class ImpairmentSettings
{
    public static IReadOnlyList<Field> Fields { get; } =
    [
        new("bypass", "直通", "电平", 0, 1, 1, Toggle: true),
        new("mute", "静音", "电平", 0, 1, 1, Toggle: true),
        new("gainDb", "增益", "电平", -60, 24, 0.5, Unit: "dB"),
        new("invert", "反相", "电平", 0, 1, 1, Toggle: true),
        new("clip", "削波电平", "电平", 0, 100, 1, Unit: "% FS"),
        new("bits", "量化位数", "电平", 0, 16, 1, Unit: "bit"),
        new("compressThresholdDb", "压缩门限", "电平", -60, 0, 1, -18, "dBFS"),
        new("compressRatio", "压缩比", "电平", 1, 20, 0.1, 1, ":1"),

        new("highpassHz", "高通截止频率", "滤波与回声", 0, 4000, 1, Unit: "Hz"),
        new("lowpassHz", "低通截止频率", "滤波与回声", 0, 5800, 1, Unit: "Hz"),
        new("notchHz", "陷波中心频率", "滤波与回声", 0, 5800, 1, Unit: "Hz"),
        new("notchQ", "陷波 Q 值", "滤波与回声", 0.3, 30, 0.1, 4),
        new("echoPct", "第 1 路回声强度", "滤波与回声", -90, 90, 1, Unit: "%"),
        new("echoMs", "第 1 路回声延迟", "滤波与回声", 1, 700, 1, 32, "ms"),
        new("reflectionPct", "第 2 路回声强度", "滤波与回声", -90, 90, 1, Unit: "%"),
        new("reflectionMs", "第 2 路回声延迟", "滤波与回声", 1, 700, 1, 61, "ms"),

        new("whitePct", "白噪声 RMS", "噪声与调幅", 0, 50, 0.1, Unit: "% FS"),
        new("pinkPct", "粉红噪声 RMS（约）", "噪声与调幅", 0, 50, 0.1, Unit: "% FS"),
        new("humPct", "工频干扰幅度", "噪声与调幅", 0, 50, 0.1, Unit: "% FS"),
        new("humHz", "工频基频", "噪声与调幅", 50, 60, 10, 50, "Hz"),
        new("tonePct", "干扰单音幅度", "噪声与调幅", 0, 70, 0.1, Unit: "% FS"),
        new("toneHz", "干扰单音频率", "噪声与调幅", 20, 5800, 1, 1200, "Hz"),
        new("impulsePct", "脉冲噪声幅度", "噪声与调幅", 0, 100, 1, Unit: "% FS"),
        new("impulsesPerSecond", "平均脉冲次数", "噪声与调幅", 0, 300, 0.1, 4, "次/秒"),
        new("fadePct", "周期性衰落深度", "噪声与调幅", 0, 100, 1, Unit: "%"),
        new("fadeHz", "衰落频率", "噪声与调幅", 0.05, 120, 0.05, 2, "Hz"),
        new("seed", "随机种子", "噪声与调幅", 0, int.MaxValue, 1, 1),

        new("delayMs", "固定延迟", "时序与断续", 0, 1500, 1, Unit: "ms"),
        new("jitterMs", "块延迟抖动", "时序与断续", 0, 150, 1, Unit: "ms"),
        new("clockPpm", "采样时钟偏移", "时序与断续", -5000, 5000, 1, Unit: "ppm"),
        new("lossPct", "独立块丢失率", "时序与断续", 0, 100, 0.1, Unit: "%"),
        new("burstPct", "每块触发突发丢失", "时序与断续", 0, 100, 0.1, Unit: "%"),
        new("burstMs", "突发丢失时长", "时序与断续", 20, 1500, 20, 120, "ms"),
    ];

    private static readonly FrozenDictionary<string, Field> ByKey = Fields.ToFrozenDictionary(field => field.Key);

    public static IReadOnlyList<Preset> Presets { get; } =
    [
        new("干净线路", new()),
        new("电话话带", new()
        {
            ["highpassHz"] = 300, ["lowpassHz"] = 3400, ["whitePct"] = 0.6, ["humPct"] = 0.8,
            ["echoPct"] = 9, ["echoMs"] = 24, ["compressRatio"] = 2,
        }),
        new("房间混响", new()
        {
            ["echoPct"] = 33, ["echoMs"] = 19, ["reflectionPct"] = -20, ["reflectionMs"] = 47,
            ["pinkPct"] = 0.9, ["lowpassHz"] = 4200,
        }),
        new("嘈杂对讲", new()
        {
            ["highpassHz"] = 450, ["lowpassHz"] = 2800, ["notchHz"] = 1700, ["whitePct"] = 2.2,
            ["impulsePct"] = 45, ["impulsesPerSecond"] = 10, ["fadePct"] = 35, ["fadeHz"] = 4,
            ["bits"] = 8, ["clip"] = 58,
        }),
        new("断续链路", new()
        {
            ["delayMs"] = 140, ["jitterMs"] = 6, ["lossPct"] = 1.5, ["burstPct"] = 0.5,
            ["burstMs"] = 120, ["clockPpm"] = 350,
        }),
        new("同频干扰", new() { ["tonePct"] = 7, ["toneHz"] = 1200, ["humPct"] = 2, ["pinkPct"] = 1.2 }),
    ];

    public static ImpairmentSettings Clean { get; } = new(new Dictionary<string, double>());

    private ImpairmentSettings(Dictionary<string, double> values)
    {
        Values = Fields.ToFrozenDictionary(field => field.Key, field => values.GetValueOrDefault(field.Key, field.Default));
        IsClean = this["bypass"] != 0 || (this["compressRatio"] == 1
            && this["mute"] == 0 && this["gainDb"] == 0 && this["invert"] == 0 && this["clip"] == 0 && this["bits"] == 0
            && this["highpassHz"] == 0 && this["lowpassHz"] == 0 && this["notchHz"] == 0
            && this["echoPct"] == 0 && this["reflectionPct"] == 0 && this["whitePct"] == 0 && this["pinkPct"] == 0
            && this["humPct"] == 0 && this["tonePct"] == 0 && this["impulsePct"] * this["impulsesPerSecond"] == 0
            && this["fadePct"] == 0 && this["delayMs"] == 0 && this["jitterMs"] == 0 && this["clockPpm"] == 0
            && this["lossPct"] == 0 && this["burstPct"] == 0);
    }

    public IReadOnlyDictionary<string, double> Values { get; }

    public bool IsClean { get; }

    public double this[string key] => Values[key];

    public static ImpairmentSettings Create(Dictionary<string, double> values)
    {
        foreach (var (key, value) in values)
        {
            if (!ByKey.TryGetValue(key, out Field? field))
                throw new ArgumentException($"未知干扰参数：{key}。");
            if (!double.IsFinite(value) || value < field.Min || value > field.Max
                || ((field.Toggle || key is "seed" or "bits") && value != Math.Truncate(value))
                || (key == "bits" && value == 1) || (key == "humHz" && value is not (50 or 60))
                || (key == "burstMs" && value % 20 != 0))
                throw new ArgumentException($"{field.Label}的值无效。");
        }
        if (values.GetValueOrDefault("highpassHz") is > 0 and < 20
            || values.GetValueOrDefault("lowpassHz") is > 0 and < 20
            || values.GetValueOrDefault("notchHz") is > 0 and < 20)
            throw new ArgumentException("滤波频率须为 0（关闭）或至少 20 Hz。");
        return new ImpairmentSettings(values);
    }

    public sealed record Field(string Key, string Label, string Group, double Min, double Max, double Step,
        double Default = 0, string Unit = "", bool Toggle = false);

    public sealed record Preset(string Name, Dictionary<string, double> Values);
}
