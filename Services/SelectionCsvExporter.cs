using System.Globalization;
using System.Text;
using logger.Models;

namespace logger.Services;

public sealed class SelectionCsvExporter
{
    public byte[] ExportSelectedRows(SelectionResult result)
    {
        var csv = new StringBuilder();

        csv.AppendLine("PaymentId,CustomerId,Amount,Status,Channel,VendorId,CreatedAt,Token,VendorCommissionAmount");
        foreach (var row in result.SelectedRows)
        {
            csv.Append(Escape(row.PaymentId)).Append(',');
            csv.Append(Escape(row.CustomerId)).Append(',');
            csv.Append(row.Amount.ToString("0.00", CultureInfo.InvariantCulture)).Append(',');
            csv.Append(Escape(row.Status)).Append(',');
            csv.Append(Escape(row.Channel)).Append(',');
            csv.Append(Escape(row.VendorId)).Append(',');
            csv.Append(row.CreatedAt.ToString("O", CultureInfo.InvariantCulture)).Append(',');
            csv.Append(Escape(row.Token)).Append(',');
            csv.Append(row.VendorCommissionAmount?.ToString("0.00", CultureInfo.InvariantCulture) ?? "").AppendLine();
        }

        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(csv.ToString());
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var requiresQuotes = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        if (!requiresQuotes)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }
}
