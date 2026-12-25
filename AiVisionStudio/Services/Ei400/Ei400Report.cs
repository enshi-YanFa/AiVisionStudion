using System.Globalization;
using System.IO;
using System.Text;

namespace AiVisionStudio.Services;

// CSV 列只包含数值和本地固定文本，不使用工程名称或外部输入作为单元格。
internal static class Ei400Report
{
    internal static void Write(TextWriter writer, bool simulation, IReadOnlyList<Ei400Decision> records)
    {
        var header = new StringBuilder("来源,本轮件号,判定,NG工位,逻辑去向,配置OUT,双盒轮换,收令状态,收令累计,末站至收令ms,发送至收令ms");
        int cameras = records.Count == 0 ? 0 : records.Max(d => d.Frames.Length);
        for (int k = 0; k < cameras; k++) header.Append($",工位{k+1}帧号");
        bool measured = records.Any(d => d.Size != null);
        if (measured) header.Append(",尺寸工位,长px,宽px,长mm,宽mm");
        writer.WriteLine(header);
        foreach (var d in records)
        {
            var fields = new List<string>
            {
                simulation ? "离线模拟" : "板卡会话", d.Part.ToString(), d.Ok ? "OK" : "NG", d.NgStations,
                d.Outlet.ToString(), d.Output?.ToString(), d.Alternating ? "是" : "否",
                d.CommandCount.HasValue ? "已确认" : "未确认", d.CommandCount?.ToString(),
                d.ElapsedMs?.ToString("F3", CultureInfo.InvariantCulture), d.AckMs?.ToString("F3", CultureInfo.InvariantCulture)
            };
            for (int k = 0; k < cameras; k++)
                fields.Add(k < d.Frames.Length ? d.Frames[k].ToString() : "");
            if (measured) fields.AddRange(SizeFields(d.SizeStation, d.Size));
            writer.WriteLine(string.Join(",", fields));
        }
    }

    internal static string[] SizeFields(int station, Algorithm.Impl.PartSize size) => size == null
        ? ["","","","",""]
        : [$"CCD{station+1}", size.LengthPx.ToString("F3", CultureInfo.InvariantCulture),
            size.WidthPx.ToString("F3", CultureInfo.InvariantCulture), size.LengthMm?.ToString("F4", CultureInfo.InvariantCulture),
            size.WidthMm?.ToString("F4", CultureInfo.InvariantCulture)];
}
