using System.Globalization;
using System.Text;
using QRCoder;
using Microsoft.EntityFrameworkCore;
using TixHub.Api.Data;

namespace TixHub.Api.Services;

public static class TicketDocuments
{
    public static async Task<List<(OrderSeat Ticket, string Seat)>> TicketsAsync(AppDb db, Guid orderId)
    {
        var rows = await (
            from t in db.OrderSeats
            join s in db.Seats on t.SeatId equals s.Id
            where t.OrderId == orderId && t.Code != null
            select new { t, s }).ToListAsync();
        return rows.Select(r => (r.t, $"{r.s.Section} / {r.s.Row} / {r.s.Number}")).ToList();
    }

    public static async Task<byte[]?> ForOrderAsync(AppDb db, Guid orderId)
    {
        var tickets = await TicketsAsync(db, orderId);
        if (tickets.Count == 0) return null;
        var eventId = tickets[0].Ticket.EventId;
        var title = await db.Events.Where(e => e.Id == eventId).Select(e => e.Title).FirstAsync();
        return Pdf(title, tickets);
    }

    public static byte[] QrPng(string code)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(code, QRCodeGenerator.ECCLevel.M);
        return new PngByteQRCode(data).GetGraphic(8);
    }

    public static byte[] Pdf(string eventTitle, IReadOnlyList<(OrderSeat Ticket, string Seat)> tickets)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
        };
        var kids = new List<string>();

        foreach (var (ticket, seat) in tickets)
        {
            var c = new StringBuilder();
            Line(c, 780, 20, eventTitle);
            Line(c, 750, 14, $"{ticket.CategoryName} - {seat}");
            Line(c, 728, 12, $"Price: {ticket.Price.ToString("0.00", CultureInfo.InvariantCulture)}");
            Line(c, 706, 10, ticket.Code!);

            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(ticket.Code!, QRCodeGenerator.ECCLevel.M);
            var matrix = data.ModuleMatrix;
            for (var y = 0; y < matrix.Count; y++)
                for (var x = 0; x < matrix[y].Length; x++)
                    if (matrix[y][x]) c.Append($"{60 + x * 6} {660 - y * 6} 6 6 re\n");
            c.Append("f\n");

            var page = objects.Count + 1;
            kids.Add($"{page} 0 R");
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {page + 1} 0 R >>");
            objects.Add($"<< /Length {c.Length} >>\nstream\n{c}endstream");
        }

        objects[1] = $"<< /Type /Pages /Kids [{string.Join(' ', kids)}] /Count {kids.Count} >>";

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) pdf.Append($"{o:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private static void Line(StringBuilder c, int y, int size, string text)
    {
        var safe = new string(text.Select(ch => ch is >= ' ' and <= '~' ? ch : '?').ToArray())
            .Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
        c.Append($"BT /F1 {size} Tf 60 {y} Td ({safe}) Tj ET\n");
    }
}
