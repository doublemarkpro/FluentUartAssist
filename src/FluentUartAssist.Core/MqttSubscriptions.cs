using System.Text;

namespace FluentUartAssist.Core;

public static class MqttSubscriptions
{
    // Commas, semicolons and spaces inside a topic are literal. WinUI also uses lone CRs.
    public static string[] Parse(string text)
    {
        using var input = new StringReader(text);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var topics = new List<string>();
        int line = 0;
        while (input.ReadLine() is { } value)
        {
            line++;
            string topic = value.Trim();
            if (topic.Length == 0 || !seen.Add(topic)) continue;
            string prefix = $"订阅主题第 {line} 行";
            if (topic.Contains('\0') || Encoding.UTF8.GetByteCount(topic) > ushort.MaxValue)
                throw new ArgumentException(prefix + "不能包含空字符，UTF-8 长度最多为 65535 字节。");
            for (int i = 0; i < topic.Length; i++)
            {
                bool start = i == 0 || topic[i - 1] == '/';
                bool end = i == topic.Length - 1;
                if (topic[i] == '#' && (!start || !end))
                    throw new ArgumentException(prefix + "的 # 必须单独占据最后一级，例如 device/#。");
                if (topic[i] == '+' && (!start || !end && topic[i + 1] != '/'))
                    throw new ArgumentException(prefix + "的 + 必须单独占据一级，例如 device/+/status。");
            }
            topics.Add(topic);
        }
        return topics.ToArray();
    }
}
