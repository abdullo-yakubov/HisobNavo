using System.Globalization;
using ClosedXML.Excel;
using HisobNavo.Application.Abstractions;

namespace HisobNavo.Infrastructure.Excel;

/// <summary>XLSX read/write via ClosedXML. Uploaded formulas are read as cached values; written strings are always text cells (never formulas).</summary>
internal sealed class ExcelService : IExcelService
{
    public byte[] Write(IReadOnlyList<ExcelSheet> sheets)
    {
        using var workbook = new XLWorkbook();
        foreach (var sheet in sheets)
        {
            var name = sheet.Name.Length > 31 ? sheet.Name[..31] : sheet.Name;
            var ws = workbook.Worksheets.Add(name);
            for (var c = 0; c < sheet.Headers.Count; c++)
            {
                ws.Cell(1, c + 1).Value = sheet.Headers[c];
            }

            ws.Row(1).Style.Font.Bold = true;
            for (var r = 0; r < sheet.Rows.Count; r++)
            {
                var row = sheet.Rows[r];
                for (var c = 0; c < row.Count; c++)
                {
                    ws.Cell(r + 2, c + 1).Value = ToCell(row[c]);
                }
            }

            ws.SheetView.FreezeRows(1);
            ws.Columns().AdjustToContents(1, Math.Min(sheet.Rows.Count + 1, 200));
        }

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    public IReadOnlyList<IReadOnlyDictionary<string, string?>> Read(Stream stream, int maxRows)
    {
        using var workbook = new XLWorkbook(stream);
        var ws = workbook.Worksheets.FirstOrDefault();
        var used = ws?.RangeUsed();
        if (ws is null || used is null)
        {
            return [];
        }

        var lastColumn = used.LastColumn().ColumnNumber();
        var headers = new List<(int Column, string Name)>();
        for (var c = 1; c <= lastColumn; c++)
        {
            var header = ws.Cell(1, c).GetString().Trim();
            if (header.Length > 0)
            {
                headers.Add((c, header.ToLowerInvariant()));
            }
        }

        var result = new List<IReadOnlyDictionary<string, string?>>();
        var lastRow = used.LastRow().RowNumber();
        for (var r = 2; r <= lastRow && result.Count < maxRows; r++)
        {
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var any = false;
            foreach (var (column, name) in headers)
            {
                var value = CellText(ws.Cell(r, column));
                values[name] = value;
                any |= value is not null;
            }

            if (any)
            {
                result.Add(values);
            }
        }

        return result;
    }

    private static string? CellText(IXLCell cell)
    {
        var value = cell.Value;
        var text = value.Type switch
        {
            XLDataType.Blank => null,
            XLDataType.Number => value.GetNumber().ToString(CultureInfo.InvariantCulture),
            XLDataType.DateTime => value.GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            XLDataType.Boolean => value.GetBoolean() ? "true" : "false",
            XLDataType.Error => null,
            _ => value.ToString(CultureInfo.InvariantCulture),
        };
        text = text?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static XLCellValue ToCell(object? value) => value switch
    {
        null => Blank.Value,
        string s => s,
        decimal d => d,
        int i => i,
        long l => l,
        double db => db,
        bool b => b,
        DateTime dt => dt,
        DateOnly d => d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture),
        Guid g => g.ToString(),
        Enum e => e.ToString(),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };
}
