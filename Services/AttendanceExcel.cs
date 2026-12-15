using ClosedXML.Excel;

namespace MeetingCheckin;

// 產生會議簽到單 Excel（格式照醫院原本的紙本簽到單）
internal static class AttendanceExcel
{
    private static readonly string[] Headers =
    [
        "簽到時間", "簽退時間", "單位", "姓名（員工編號）", "職稱",
        "出席狀況", "代理人單位", "代理人姓名（員工編號）", "未出席原因"
    ];

    private static readonly double[] Widths = [12, 12, 16, 22, 14, 11, 16, 27, 20];

    public static byte[] Create(SheetMeeting meeting, List<SheetRow> rows)
    {
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("簽到名單");
        ws.Style.Font.FontName = "Microsoft JhengHei";
        ws.Style.Font.FontSize = 11;
        ws.ShowGridLines = false;

        for (var i = 0; i < Widths.Length; i++)
            ws.Column(i + 1).Width = Widths[i];

        WriteTitle(ws, 1, "示範醫院", 14, 24);
        WriteTitle(ws, 2, meeting.Name, 18, 30);
        WriteTitle(ws, 3, GetSubtitle(meeting), 14, 24);

        ws.Cell("A4").Value = $"時間：{meeting.Date} {meeting.Start}～{meeting.End}";
        ws.Cell("E4").Value = $"地點：{(meeting.Location == "" ? "無" : meeting.Location)}";
        ws.Range("A4:D4").Merge();
        ws.Range("E4:I4").Merge();

        for (var i = 0; i < Headers.Length; i++)
            ws.Cell(5, i + 1).Value = Headers[i];
        var header = ws.Range(5, 1, 5, Headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Font.FontSize = 12;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#EDEDED");
        ws.Row(5).Height = 26;

        var r = 6;
        foreach (var row in rows)
        {
            string[] values =
            [
                row.In, row.Out, row.Department, FormatPerson(row.Name, row.EmpNo), row.Title,
                row.Status, row.ProxyDepartment, FormatPerson(row.ProxyName, row.ProxyEmpNo), row.Reason
            ];
            for (var c = 0; c < values.Length; c++)
                ws.Cell(r, c + 1).Value = values[c];
            ws.Row(r).Height = 22;
            r++;
        }

        var table = ws.Range(5, 1, Math.Max(r - 1, 5), Headers.Length);
        table.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        table.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        table.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        table.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        table.Style.Alignment.WrapText = true;

        // 統計：表格下面空一行
        ws.Cell(r + 1, 1).Value = string.Join("　　", GetSummary(meeting, rows));
        ws.Range(r + 1, 1, r + 1, Headers.Length).Merge();
        ws.Cell(r + 1, 1).Style.Font.Bold = true;

        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.FitToPages(1, 0);
        ws.PageSetup.SetRowsToRepeatAtTop(5, 5);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void WriteTitle(IXLWorksheet ws, int row, string text, int fontSize, double height)
    {
        ws.Cell(row, 1).Value = text;
        var range = ws.Range(row, 1, row, Headers.Length).Merge();
        range.Style.Font.Bold = true;
        range.Style.Font.FontSize = fontSize;
        range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        ws.Row(row).Height = height;
    }

    // 例如「115年度 第一季會議簽到單」
    private static string GetSubtitle(SheetMeeting meeting)
    {
        var text = "";
        if (int.TryParse(meeting.Date[..4], out var year) && year > 1911)
            text = $"{year - 1911}年度";
        if (meeting.Subtitle != "")
            text += " " + meeting.Subtitle;
        return text + "會議簽到單";
    }

    private static string FormatPerson(string name, string id) => id == "" ? name : $"{name}（{id}）";

    // 出席統計：開放非名單人員的會議只算實到人數；其他會議用受邀名單算出席率
    public static List<string> GetSummary(SheetMeeting meeting, List<SheetRow> rows)
    {
        if (meeting.WalkIn)
            return [$"實到人數：{rows.Count(x => x.In != "")}", "開放非名單人員加入，不計算出席率"];

        var invited = rows.Where(x => x.Source == "invited").ToList();
        var attended = invited.Count(x => x.In != "");
        var rate = invited.Count == 0 ? 0 : (int)Math.Round(attended * 100.0 / invited.Count, MidpointRounding.AwayFromZero);
        return [$"應到人數：{invited.Count}", $"實到人數：{attended}", $"出席率：{rate}%"];
    }
}
