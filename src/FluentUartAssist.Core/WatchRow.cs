namespace FluentUartAssist.Core;

public sealed record WatchRow(int Index, int FieldIndex, string Group, string Field, string Value, string Raw,
    string Status, string Time)
{
    public static IEnumerable<WatchRow> Read(PollGroup group, int index, byte[]? bytes, DateTime? last, bool failed, bool? paused = null)
    {
        for (int i = 0; i < group.Fields.Length; i++)
        {
            var f = group.Fields[i];
            if (!f.Watched) continue;
            var value = f.Decode(bytes);
            yield return new(index, i, $"站 {group.Unit} · {group.Name}", f.Name, $"{value.Text} {f.Unit}".TrimEnd(),
                value.Raw, failed ? bytes == null ? "读取失败" : "失败 · 上次值" :
                paused == true ? "已暂停" : paused == null && !group.Enabled ? "未参与轮询" : value.Status, last?.ToString("HH:mm:ss.fff") ?? "—");
        }
    }
}
