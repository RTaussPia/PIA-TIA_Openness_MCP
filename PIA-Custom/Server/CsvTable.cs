using System.IO;
using System.Text;
using System.Text.Json;

namespace Pia.Custom;

internal static class CsvTable
{
    private static readonly UTF8Encoding Utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
    private static readonly char[] SpecialCharacters = { ',', '"', '\r', '\n' };

    internal static void Write(Stream stream, string[] columns, JsonElement[][] rows)
    {
        using var writer = new StreamWriter(stream, Utf8WithBom, bufferSize: 1024, leaveOpen: true) { NewLine = "\r\n" };
        for (int index = 0; index < columns.Length; index++)
        {
            if (index != 0) writer.Write(',');
            WriteText(writer, columns[index]);
        }
        writer.WriteLine();

        foreach (var row in rows)
        {
            for (int index = 0; index < row.Length; index++)
            {
                if (index != 0) writer.Write(',');
                var cell = row[index];
                switch (cell.ValueKind)
                {
                    case JsonValueKind.String:
                        WriteText(writer, cell.GetString()!);
                        break;
                    case JsonValueKind.Null:
                        WriteField(writer, "");
                        break;
                    default:
                        writer.Write(cell.GetRawText());
                        break;
                }
            }
            writer.WriteLine();
        }
    }

    private static void WriteText(TextWriter writer, string value)
    {
        // Quoting alone does not prevent spreadsheet applications from evaluating formulas.
        string trimmed = value.TrimStart();
        if ((value.Length != 0 && value[0] is '\t' or '\r' or '\n') ||
            (trimmed.Length != 0 && trimmed[0] is '=' or '+' or '-' or '@' or '\uFF1D' or '\uFF0B' or '\uFF0D' or '\uFF20'))
            value = "'" + value;
        WriteField(writer, value);
    }

    private static void WriteField(TextWriter writer, string value)
    {
        if (value.Length != 0 && value.IndexOfAny(SpecialCharacters) < 0)
        {
            writer.Write(value);
            return;
        }
        writer.Write('"');
        writer.Write(value.Replace("\"", "\"\""));
        writer.Write('"');
    }
}
