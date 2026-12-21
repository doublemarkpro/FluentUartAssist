using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace FluentUartAssist.Core;

public static class CommandCsv
{
    public static string Write(IEnumerable<CommandSpec> items)
    {
        static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        var output = new StringBuilder("名称,内容,格式,编码,分组,行尾,转义,校验,匹配,间隔ms,重复\r\n");
        foreach (var item in items)
        {
            string[] values = [item.Name, item.Payload, item.Format.ToString(), item.Encoding.ToString(), item.Group,
                item.Ending.ToString(), item.Escapes ? "1" : "0", item.Check.ToString(), item.Trigger, item.DelayMs.ToString(),
                item.RepeatCount.ToString()];
            output.AppendJoin(',', values.Select(Quote)).Append("\r\n");
        }
        return output.ToString();
    }

    public static List<CommandSpec> Read(byte[] data)
    {
        if (data.Length > 4 * 1024 * 1024) throw new InvalidDataException("指令 CSV 不能超过 4 MiB");
        string content;
        try { content = Charset.Utf8.EncodingFor(true).GetString(data); }
        catch (DecoderFallbackException) { content = Charset.Gbk.EncodingFor(true).GetString(data); }
        using var csv = new TextFieldParser(new StringReader(content.TrimStart('\uFEFF'))) { TrimWhiteSpace = false };
        csv.SetDelimiters(",");
        var header = csv.ReadFields() ?? throw new InvalidDataException("CSV 为空");
        int Find(params string[] aliases) => Array.FindIndex(header, h => aliases.Contains(h.Trim(), StringComparer.OrdinalIgnoreCase));
        int name = Find("名称", "指令名称", "指令名", "备注", "Name", "Comment", "描述");
        int value = Find("内容", "指令", "发送内容", "指令内容", "指令数据", "指令应答模板", "发送数据", "回复数据", "应答内容", "数据", "Data", "Payload", "Command", "Send", "Reply");
        int kind = Find("格式", "数据格式", "数据类型", "类型", "发送格式", "Format", "Type", "Hex", "HEX发送");
        int group = Find("分组", "组名", "Group");
        int encoding = Find("编码", "Encoding");
        int end = Find("行尾", "Ending", "结束符");
        int escape = Find("转义", "Escapes");
        int check = Find("校验", "CRC", "Check");
        int trigger = Find("匹配", "匹配内容", "匹配数据", "指令匹配模板", "接收数据", "Trigger", "Match");
        int delay = Find("间隔ms", "间隔", "延时", "延迟", "延时(ms)", "延时ms", "Delay", "DelayMs");
        int repeat = Find("重复", "重复次数", "Repeat", "RepeatCount");
        if (value < 0) throw new InvalidDataException("未找到内容列。请使用带有「名称,内容,格式」表头的 CSV。");
        var list = new List<CommandSpec>();
        while (!csv.EndOfData)
        {
            var row = csv.ReadFields();
            if (row == null || row.All(string.IsNullOrWhiteSpace)) continue;
            if (list.Count >= CommandLibrary.Limit) throw new InvalidDataException("一次最多导入 500 条指令");
            InvalidDataException Error(string field) => new($"第 {list.Count + 1} 条记录的{field}无效");
            string Get(int column, string fallback = "") => column < 0 || column >= row.Length ? fallback : row[column];
            string Tag(int column) => Get(column).Trim().ToUpperInvariant().Replace("-", "");
            var format = Tag(kind) switch
            {
                "" or "TEXT" or "ASCII" or "字符串" or "文本" or "0" or "FALSE" => WireFormat.Text,
                "HEX" or "十六进制" or "16进制" or "1" or "TRUE" => WireFormat.Hex,
                _ => throw Error("格式")
            };
            var codec = Tag(encoding) switch
            {
                "" or "UTF8" => Charset.Utf8,
                "ASCII" => Charset.Ascii,
                "GB2312" => Charset.Gb2312,
                "GBK" or "ANSI" or "CP936" => Charset.Gbk,
                _ => throw Error("编码")
            };
            var ending = Tag(end) switch
            {
                "" or "NONE" or "无附加" => LineEnding.None, "CR" => LineEnding.Cr,
                "LF" => LineEnding.Lf, "CRLF" => LineEnding.CrLf, _ => throw Error("行尾")
            };
            var checksum = Tag(check) switch
            {
                "" or "NONE" or "无" => Checksum.None, "MODBUS" or "CRC16/MODBUS" or "CRC16" => Checksum.Modbus,
                "SUM8" => Checksum.Sum8, "XOR8" => Checksum.Xor8, _ => throw Error("校验")
            };
            bool escapes = Tag(escape) switch
            {
                "1" or "TRUE" or "是" => true, "" or "0" or "FALSE" or "否" => false, _ => throw Error("转义设置")
            };
            int ms = 0;
            if (Get(delay).Length > 0 && (!int.TryParse(Get(delay), out ms) || ms is < 0 or > 3600000))
                throw Error("间隔");
            int times = 1;
            if (Get(repeat).Length > 0 && (!int.TryParse(Get(repeat), out times) || times is < 1 or > 10000))
                throw Error("重复次数");
            string title = Get(name).Trim(), folder = Get(group).Trim();
            var item = new CommandSpec(title.Length > 0 ? title : $"导入 {list.Count + 1}", Get(value), format,
                ending, codec, escapes, checksum, folder.Length == 0 ? "导入" : folder, Get(trigger), ms, times);
            if (item.Name.Length > 64 || item.Group.Length > 48 || item.Group == "全部分组" || item.Payload.Length > 196608
                || item.Build().Bytes.Length == 0 || item.Trigger.Length > 0 && item.Pattern().Bytes.Length is 0 or > 1024)
                throw Error("指令或匹配内容");
            list.Add(item);
        }
        return list.Count > 0 ? list : throw new InvalidDataException("CSV 中没有指令");
    }
}
