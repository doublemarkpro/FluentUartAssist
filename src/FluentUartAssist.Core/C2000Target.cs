using System.Xml.Linq;

namespace FluentUartAssist.Core;

public enum C2000Probe { XDS200, XDS110, XDS100v2, Custom }

internal static class C2000Target
{
    // Match CCS TargetConfigurationGenerator's USB, single-device output. In particular,
    // XDS2xx uses the 560 C28x driver, and only F28035 needs the additional CLA driver.
    public static XDocument Create(string model, C2000Probe probe)
    {
        if (model is not ("F2806" or "F28035")) throw new InvalidDataException("请选择 F2806 或 F28035。");
        var (connection, driver, description) = probe switch
        {
            C2000Probe.XDS200 => ("TIXDS2XXUSB_Connection.xml", "tixds560", "XDS2xx"),
            C2000Probe.XDS110 => ("TIXDS110_Connection.xml", "tixds510", "XDS110"),
            C2000Probe.XDS100v2 => ("TIXDS100v2_Connection.xml", "tixds100v2", "XDS100v2"),
            _ => throw new InvalidDataException("请选择支持的 XDS 烧录器或使用自定义目标配置。")
        };
        string adapter = $"Texas Instruments {description} USB Debug Probe";
        string device = "TMS320" + model;
        static XElement Node(string name, string id, params object?[] children) =>
            new(name, new XAttribute("XML_version", "1.2"), new XAttribute("id", id), children);
        static XElement Reference(string folder, string file, string id) =>
            Node("instance", id, new XAttribute("href", $"{folder}/{file}"), new XAttribute("xml", file),
                new XAttribute("xmlpath", folder), folder == "drivers" ? null : new XAttribute("desc", id));

        return new XDocument(Node("configurations", "configurations_0",
            Node("configuration", "configuration_0",
                Reference("connections", connection, adapter),
                Node("connection", adapter,
                    Reference("drivers", driver + "c28x.xml", "drivers"),
                    model == "F28035" ? Reference("drivers", driver + "cla.xml", "drivers") : null,
                    Node("platform", "platform_0", Reference("devices", model.ToLowerInvariant() + ".xml", device))))));
    }

    public static void CheckInstallation(string tool, XDocument config)
    {
        // Use the target database of the selected DSLite, never another installed CCS version.
        string database = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(tool)!, "..", "..", "common", "targetdb"));
        foreach (var element in config.Descendants("instance"))
        {
            string file = element.Attribute("href")!.Value;
            if (!File.Exists(Path.Combine(database, file)))
                throw new InvalidDataException($"当前 DSLite 缺少 {file}。请安装 TI 的 C2000 和 XDS 支持，或在设置中选择完整的 CCS / UniFlash。");
        }
    }
}
